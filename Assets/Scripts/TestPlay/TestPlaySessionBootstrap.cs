using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>Reusable host. Each rematch owns fresh session IDs, inputs and assets.</summary>
public sealed class TestPlaySessionBootstrap : MonoBehaviour
{
    public GameSession Session { get; private set; }
    public Camera gameCamera;
    [Tooltip("プレイヤー機体用。シーン配置の TestPlayHUDCanvas。未設定時は実行時生成。")]
    public GameObject hudCanvas;
    [Tooltip("実行時生成機体へコピーするPresentation mapping。未設定時は既存の空mappingのまま。")]
    public TestPlayPresentationRuntime presentationTemplate;
    [Tooltip("自機スロット。未設定時はセッション都度 SessionMech を生成する。")]
    public TestPlayMechSlot playerSlot;
    [Tooltip("相手機スロット。未設定時はセッション都度 SessionMech を生成する。")]
    public TestPlayMechSlot opponentSlot;
    public string Status { get; private set; } = "Created";
    public string Failure { get; private set; }
    public bool CombatEnded => Session != null && Session.IsCombatEnded;
    TestPlayBufferedInputProvider keyboard;
    TestPlayCameraController cameraAdapter;
    TestPlayController previousController;
    Camera previousCamera;
    bool ownsCameraAdapter, destroyed, restarting;
    CancellationTokenSource loading;
    Task startTask, stopTask;
    string firstSource, secondSource;
    TestPlayBattleDefinition battleDefinition;
    readonly List<TestPlayCpuInputProvider> cpuProviders = new List<TestPlayCpuInputProvider>();
    public TestPlayCpuSettings OpponentCpuSettings { get; private set; } = new TestPlayCpuSettings();
    public TestPlayCpuInputProvider OpponentCpu { get; private set; }

    public Task StartAsync(string firstPath, string secondPath, CancellationToken token = default)
        => StartWithCpuAsync(firstPath, secondPath, new TestPlayCpuSettings(), token);

    public Task StartWithCpuAsync(string firstPath, string secondPath, TestPlayCpuSettings cpuSettings,
        CancellationToken token = default)
    {
        if (destroyed || restarting || Status == "Loading" || Status == "Running" || Status == "Stopping" ||
            (startTask != null && !startTask.IsCompleted) || (stopTask != null && !stopTask.IsCompleted))
            throw new InvalidOperationException("起動・停止処理の完了後に開始してください。");
        OpponentCpuSettings = cpuSettings ?? throw new ArgumentNullException(nameof(cpuSettings));
        battleDefinition = null;
        return BeginStart(firstPath, secondPath, token);
    }

    public Task StartBattleAsync(TestPlayBattleDefinition definition, CancellationToken token = default)
    {
        if (definition == null) throw new ArgumentNullException(nameof(definition));
        if (destroyed || restarting || Status == "Loading" || Status == "Running" || Status == "Stopping" ||
            (startTask != null && !startTask.IsCompleted) || (stopTask != null && !stopTask.IsCompleted))
            throw new InvalidOperationException("起動・停止処理の完了後に開始してください。");
        battleDefinition = definition;
        return BeginStart(null, null, token);
    }

    Task BeginStart(string firstPath, string secondPath, CancellationToken token)
    {
        firstSource = firstPath; secondSource = secondPath;
        Status = "Loading"; Failure = null; stopTask = null; Session = null;
        loading = CancellationTokenSource.CreateLinkedTokenSource(token);
        return startTask = StartCoreAsync(firstPath, secondPath, loading.Token);
    }

    async Task StartCoreAsync(string firstPath, string secondPath, CancellationToken token)
    {
        try
        {
            int localIndex = 1;
            if (battleDefinition != null)
                for (int i = 0; i < battleDefinition.Participants.Count; i++)
                    if (battleDefinition.Participants[i].ParticipantId == battleDefinition.LocalParticipantId) localIndex = i + 1;
            keyboard = new TestPlayBufferedInputProvider(localIndex);
            foreach (var previous in cpuProviders) previous.Dispose(); cpuProviders.Clear();
            OpponentCpu = battleDefinition == null && OpponentCpuSettings.Mode == TestPlayCpuMode.Cpu
                ? new TestPlayCpuInputProvider(OpponentCpuSettings) : null;
            if (OpponentCpu != null) cpuProviders.Add(OpponentCpu);
            if (gameCamera != null)
            {
                var adapter = gameCamera.GetComponent<TestPlayCameraController>();
                if (adapter != null && adapter.cameraModeActive)
                    throw new InvalidOperationException("カメラは使用中です。");
                ownsCameraAdapter = adapter == null;
                cameraAdapter = adapter != null ? adapter : gameCamera.gameObject.AddComponent<TestPlayCameraController>();
                previousController = cameraAdapter.controller;
                previousCamera = cameraAdapter.controlledCamera;
                cameraAdapter.controlledCamera = gameCamera;
            }
            var spawns = new List<TestPlayMechSpawn>();
            if (battleDefinition == null) spawns.AddRange(new[] {
                CreateSpawn(firstPath, playerSlot, new Vector3(-3, 0, 0), Quaternion.identity,
                    keyboard, cameraAdapter, showHud: true, hudCanvas, presentationTemplate),
                CreateSpawn(secondPath, opponentSlot, new Vector3(3, 0, 12), Quaternion.Euler(0, 180, 0),
                    (ITestPlayInputProvider)OpponentCpu ?? new TestPlayIdleInputProvider(), null, showHud: false, null, presentationTemplate)
            });
            else foreach (var p in battleDefinition.Participants)
            {
                bool local = p.ParticipantId == battleDefinition.LocalParticipantId;
                var cpu = p.Input == TestPlayParticipantInput.Cpu ? new TestPlayCpuInputProvider(p.Cpu) : null;
                if (cpu != null) { cpuProviders.Add(cpu); if (OpponentCpu == null) { OpponentCpu = cpu; OpponentCpuSettings = p.Cpu; } }
                var spawn = CreateSpawn(p.SourcePath, local ? playerSlot : spawns.Exists(x => x.Host == opponentSlot?.gameObject) ? null : opponentSlot,
                    new Vector3(p.SpawnIndex * 5, 0, local ? 0 : 12), local ? Quaternion.identity : Quaternion.Euler(0, 180, 0),
                    local ? keyboard : (ITestPlayInputProvider)cpu ?? new TestPlayIdleInputProvider(), local ? cameraAdapter : null,
                    local, local ? hudCanvas : null, presentationTemplate);
                spawn.ParticipantId = p.ParticipantId; spawn.TeamId = p.TeamId; spawns.Add(spawn);
            }
            Session = await GameSession.CreateAsync(spawns, TestPlaySessionClock.Automatic, token, battleDefinition);
            token.ThrowIfCancellationRequested();
            Session.Start();
            Session.LocalMech.Controller.GetComponent<TestPlayHudRuntime>()?.BindSessionNavigation(Session);
            Status = "Running";
        }
        catch (Exception e)
        {
            Failure = e.Message;
            try { if (Session != null) await Session.StopAsync(); }
            finally { OpponentCpu?.Dispose(); await RestoreCameraAsync(); keyboard = null; Status = e is OperationCanceledException ? "Cancelled" : "Faulted"; }
            throw;
        }
        finally { loading.Dispose(); loading = null; }
    }

    public async Task RestartAsync(CancellationToken token = default)
    {
        if (destroyed || restarting || Status == "Created" || Status == "Loading" || Status == "Stopping")
            throw new InvalidOperationException("再戦できる状態ではありません。");
        restarting = true;
        try
        {
            await StopAsync();
            token.ThrowIfCancellationRequested();
            if (destroyed) throw new OperationCanceledException();
            await BeginStart(firstSource, secondSource, token);
        }
        finally { restarting = false; }
    }

    async void Update()
    {
        if (Status != "Running" || Time.timeScale == 0f) return;
        try
        {
            AdvanceInput(TestPlayKeyboardInput.Sample(cameraAdapter), Time.deltaTime);
        }
        catch (Exception e)
        {
            Status = "Faulted"; Failure = e.Message;
            Debug.LogException(e);
            try { await StopAsync(); } catch (Exception cleanup) { Debug.LogException(cleanup); }
        }
    }

    // Explicit frame input for automation/replay hosts; disable this component's Update when used.
    public int AdvanceInput(TestPlaySessionInput input, double seconds)
    {
        if (Status != "Running") throw new InvalidOperationException("セッションは実行中ではありません。");
        if (Time.timeScale == 0f) return 0;
        keyboard.Submit(CombatEnded ? default : input);
        return Session.Advance(seconds);
    }

    public Task StopAsync() => stopTask ?? (stopTask = StopCoreAsync());
    async Task StopCoreAsync()
    {
        bool failed = Status == "Faulted";
        Status = "Stopping";
        loading?.Cancel();
        if (startTask != null) try { await startTask; } catch { }
        bool cancelled = Status == "Cancelled";
        failed |= Status == "Faulted";
        try
        {
            if (Session != null) await Session.StopAsync();
            foreach (var cpu in cpuProviders) cpu.Dispose(); cpuProviders.Clear();
            await RestoreCameraAsync();
            keyboard = null;
            Status = failed ? "Faulted" : cancelled ? "Cancelled" : "Stopped";
        }
        catch (Exception e) { Status = "Faulted"; Failure = e.Message; throw; }
    }

    async Task RestoreCameraAsync()
    {
        if (cameraAdapter == null) return;
        var adapter = cameraAdapter;
        cameraAdapter = null;
        adapter.ExitTestPlayCamera();
        if (ownsCameraAdapter)
        {
            if (Application.isPlaying)
            {
                Destroy(adapter);
                while (adapter != null) await Task.Yield();
            }
            else DestroyImmediate(adapter);
        }
        else
        {
            adapter.controlledCamera = previousCamera;
            adapter.Bind(previousController);
        }
    }

    async void OnDestroy()
    {
        destroyed = true;
        try { await StopAsync(); } catch (Exception e) { Debug.LogException(e); }
    }

    static TestPlayMechSpawn CreateSpawn(string path, TestPlayMechSlot slot,
        Vector3 fallbackPosition, Quaternion fallbackRotation,
        ITestPlayInputProvider input, TestPlayCameraController camera,
        bool showHud, GameObject hudCanvas, TestPlayPresentationRuntime presentationTemplate)
    {
        bool useSlot = slot != null;
        return new TestPlayMechSpawn
        {
            SourcePath = path,
            PresentationTemplate = presentationTemplate,
            Host = useSlot ? slot.gameObject : null,
            Position = useSlot ? slot.SpawnPosition : fallbackPosition,
            Rotation = useSlot ? slot.SpawnRotation : fallbackRotation,
            Input = input,
            Camera = camera,
            ShowHud = showHud,
            HudCanvas = hudCanvas
        };
    }
}
