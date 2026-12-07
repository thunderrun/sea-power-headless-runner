using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BepInEx;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SeaPower;
using SeapowerUI;
using SeapowerUI.ViewModels;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SeaPowerHeadless;

[BepInPlugin("seapower.headless.runner", "Sea Power Headless Runner", "1.1.0")]
public sealed class ScenarioController : BaseUnityPlugin
{
    private const string Profile = "seapower-headless-v1";
    private const string Product = "SeaPwrLab";
    private string runId, mission, inbox, outbox;
    private string phase = "menu";
    private string loadError;
    private double deadline, pollAt;
    private string stepId;
    private double stepTarget;
    private int? seed;

    private void Awake()
    {
        try
        {
            if (!Application.isBatchMode || Application.productName != Product ||
                Path.GetFileName(Application.persistentDataPath) != Product)
                throw new InvalidOperationException("Expected the isolated batch-mode game copy.");

            runId = System.Environment.GetEnvironmentVariable("SEAPOWER_LAB_RUN_ID");
            if (!Guid.TryParseExact(runId, "N", out _))
                throw new InvalidDataException("Expected a unique run ID.");
            mission = Path.GetFullPath(RequiredEnvironment("SEAPOWER_LAB_MISSION"));
            string root = Path.GetFullPath(Application.streamingAssetsPath) + Path.DirectorySeparatorChar;
            if (!mission.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(mission), ".ini", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(mission))
                throw new FileNotFoundException("A scenario INI in the clone's StreamingAssets is required.");
            string mailbox = RequiredEnvironment("SEAPOWER_LAB_MAILBOX");
            inbox = Directory.CreateDirectory(Path.Combine(mailbox, "in")).FullName;
            outbox = Directory.CreateDirectory(Path.Combine(mailbox, "out")).FullName;
            Write(Path.Combine(mailbox, "hello.json"), new {
                profile = Profile, run_id = runId, pid = Process.GetCurrentProcess().Id,
                product = Product, graphics = SystemInfo.graphicsDeviceType.ToString(), batch_mode = true
            });
            Application.logMessageReceived += OnGameLog;
        }
        catch (Exception error)
        {
            Logger.LogError(error.Message);
            enabled = false;
        }
    }

    private static string RequiredEnvironment(string name) =>
        System.Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Missing " + name + ".");

    private void OnDestroy() => Application.logMessageReceived -= OnGameLog;

    private void OnGameLog(string condition, string stack, LogType type)
    {
        if (phase == "loading" && type == LogType.Exception && stack != null &&
            (stack.Contains("SeaPower.SceneCreator") || stack.Contains("SeaPower.LoadScreen")))
            FailLoad(condition);
    }

    private void Update()
    {
        double now = Time.realtimeSinceStartupAsDouble;
        if (phase == "waiting_for_menu" || phase == "loading") AdvanceLoad(now);
        if (stepId != null) AdvanceStep(now);
        if (now < pollAt) return;
        pollAt = now + 0.1;
        foreach (string path in Directory.EnumerateFiles(inbox, "*.json"))
        {
            string id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "N", out _) || id == stepId) continue;
            if (File.Exists(ReplyPath(id))) continue;
            try
            {
                JObject request = JObject.Parse(File.ReadAllText(path));
                if ((string)request["run_id"] != runId) throw new InvalidDataException("Run ID mismatch.");
                Dispatch(id, request);
            }
            catch (Exception error)
            {
                Reply(id, null, error.Message);
            }
            break;
        }
    }

    private void Dispatch(string id, JObject request)
    {
        switch ((string)request["op"])
        {
            case "status":
                Reply(id, Status());
                break;
            case "load":
                if (phase != "menu") throw new InvalidOperationException("Start a fresh process for each scenario.");
                if (request["seed"] != null && request["seed"].Type != JTokenType.Integer)
                    throw new InvalidDataException("Expected an integer seed.");
                seed = (int?)request["seed"];
                deadline = Time.realtimeSinceStartupAsDouble + 150;
                phase = "waiting_for_menu";
                Reply(id, Status());
                break;
            case "step":
                if (phase != "mission" || !WorldReady() || stepId != null)
                    throw new InvalidOperationException("A loaded, idle mission is required.");
                StartStep(id, request);
                break;
            case "ack":
                if (phase != "mission" || !WorldReady() || stepId != null)
                    throw new InvalidOperationException("A loaded, idle mission is required.");
                Reply(id, AcknowledgeMessage());
                break;
            default:
                throw new InvalidDataException("Unknown operation.");
        }
    }

    private static bool MenuReady()
    {
        // The Unity menu can exist before the game's unit catalogue is populated.
        return SceneManager.GetSceneByBuildIndex(1).isLoaded &&
            Singleton<MenuSystemViewModel>.InstanceExists(false) &&
            Singleton<Session>.InstanceExists(false) && Singleton<Session>.Instance.SessionMode == SessionMode.Game &&
            Singleton<UnitMetadataProvider>.InstanceExists(false) &&
            Singleton<UnitMetadataProvider>.Instance.UnitData != null &&
            Utils.GetSOP("vessels", "rn_ddg_county_batch2") != null;
    }

    private static bool WorldReady() => SceneManager.GetActiveScene().name == "mission" &&
        Singleton<GameMain>.InstanceExists(false) && Singleton<GameMain>.Instance._initialized &&
        !Singleton<GameMain>.Instance._closing && Singleton<MissionManager>.InstanceExists(false) &&
        Globals._playerTaskforce != null;

    private void AdvanceLoad(double now)
    {
        try
        {
            if (now >= deadline)
            {
                FailLoad("Timed out during " + phase + ".");
                return;
            }
            if (phase == "waiting_for_menu")
            {
                if (!MenuReady()) return;
                if (seed.HasValue)
                {
                    UnityEngine.Random.InitState(seed.Value);
                    Globals._rnd = new System.Random(seed.Value);
                }
                phase = "loading";
                Globals.OpenMission(mission);
                MissionManager.DoLoad();
                return;
            }
            if (WorldReady() && SaveLoadManager.IsSavingAllowed)
            {
                if (!GameTime.IsPaused()) GameTime.Pause(muteSounds: false);
                phase = "mission";
            }
        }
        catch (Exception error) { FailLoad(error.Message); }
    }

    private void FailLoad(string message)
    {
        loadError = message;
        phase = "load_failed";
    }

    private void StartStep(string id, JObject request)
    {
        if (request["seconds"] == null || (request["seconds"].Type != JTokenType.Integer &&
            request["seconds"].Type != JTokenType.Float)) throw new InvalidDataException("Expected numeric seconds.");
        double seconds = (double)request["seconds"];
        if (!(seconds >= 0.05 && seconds <= 3600)) throw new InvalidDataException("Seconds must be in [0.05, 3600].");
        if (request["speed"]?.Type != JTokenType.Integer) throw new InvalidDataException("Expected an integer speed.");
        int speed = (int)request["speed"];
        if (Array.IndexOf(new[] { 1, 2, 3, 5, 10, 20, 30 }, speed) < 0)
            throw new InvalidDataException("Unsupported clock speed.");

        if (Singleton<MissionManager>.Instance.MissionEnded)
        {
            Reply(id, new { reason = "mission_ended", status = Status() });
            return;
        }
        // Accept the normal mission briefing using its own Play button.
        if (Singleton<MenuSystemViewModel>.InstanceExists(false) &&
            Singleton<MenuSystemViewModel>.Instance.CurrentWindow is MissionBriefView view &&
            view.DataContext is MissionBriefViewModel briefing && briefing.PlayCommand?.CanExecute(null) == true)
            briefing.PlayCommand.Execute(null);

        if (MessagePaused())
        {
            Reply(id, new { reason = "message_pause", status = Status() });
            return;
        }
        stepTarget = GameTime.missionElapsedTime + seconds;
        deadline = Time.realtimeSinceStartupAsDouble + Math.Max(30, seconds * 1.5);
        GameTime.SetTimeCompression(speed);
        stepId = id;
    }

    private static bool MessagePaused() => Singleton<InputHandler>.InstanceExists(false) &&
        Singleton<InputHandler>.Instance.IsInMessagePauseMode;

    private object AcknowledgeMessage()
    {
        if (Singleton<MissionManager>.Instance.MissionEnded)
            return new { acknowledged = false, reason = "mission_ended", status = Status() };
        if (!MessagePaused())
            return new { acknowledged = false, reason = "no_message", status = Status() };

        Modal modal = null;
        if (Singleton<WindowHostManager>.InstanceExists(false))
            modal = Singleton<WindowHostManager>.Instance.CurrentHost?.Windows?.OfType<Modal>().LastOrDefault();
        if (modal is RichMissionMessageModal rich && rich.HasSecondaryAction)
            return new { acknowledged = false, reason = "choice_required", status = Status() };

        string mode;
        if (modal?.ActionCommand?.CanExecute(null) == true)
        {
            modal.ActionCommand.Execute(null);
            mode = "native_message";
        }
        else
        {
            // Some scripted notices set the input flags without a callable button in batch mode.
            var input = Singleton<InputHandler>.Instance;
            input.IsInMessagePauseMode = false;
            input.IsInPauseMode.Value = false;
            mode = "message_flags";
        }
        if (!GameTime.IsPaused()) GameTime.Pause(muteSounds: false);
        return new { acknowledged = true, reason = mode, status = Status() };
    }

    private void AdvanceStep(double now)
    {
        string reason;
        if (!WorldReady()) reason = "world_closed";
        else if (Singleton<MissionManager>.Instance.MissionEnded) reason = "mission_ended";
        else if (MessagePaused()) reason = "message_pause";
        else if (GameTime.missionElapsedTime >= stepTarget) reason = "target_reached";
        else if (GameTime.IsPaused()) reason = "paused";
        else if (now >= deadline) reason = "wall_deadline";
        else return;
        if (WorldReady() && !GameTime.IsPaused()) GameTime.Pause(muteSounds: false);
        Reply(stepId, new { reason, target_elapsed_seconds = stepTarget, status = Status() });
        stepId = null;
    }

    private object Status()
    {
        bool ready = phase == "mission" && WorldReady();
        return new {
            phase, load_error = loadError, scene = SceneManager.GetActiveScene().name,
            mission = Path.GetFileName(mission), seed_requested = seed,
            mission_status = ready ? Singleton<MissionManager>.Instance._missionStatus.ToString() : null,
            mission_ended = ready && Singleton<MissionManager>.Instance.MissionEnded,
            elapsed_seconds = ready ? GameTime.missionElapsedTime : 0,
            speed = ready ? GameTime.TimeCompression : 0, paused = ready && GameTime.IsPaused()
        };
    }

    private string ReplyPath(string id) => Path.Combine(outbox, id + ".json");

    private void Reply(string id, object data, string error = null) => Write(ReplyPath(id),
        new { profile = Profile, run_id = runId, id, ok = error == null, error, data });

    private static void Write(string path, object value)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonConvert.SerializeObject(value));
        File.Move(temp, path);
    }
}
