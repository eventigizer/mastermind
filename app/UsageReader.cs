using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;

namespace Mastermind;

/// <summary>
/// The signed-in account's plan usage — the rows Claude Code's own panel shows — off the engine's <c>get_usage</c>
/// control request: the engine a live session runs, started headless in <see cref="Folder"/>, asked over the SDK's
/// stream channel and ended, with no model turn. Read at start, every few minutes and soon after a turn ends; each
/// reading goes out as the shell's <c>usage</c> message. UI thread, the engine run off it.
/// </summary>
internal sealed class UsageReader
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Soonest = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Answer = TimeSpan.FromSeconds(20);
    private static readonly string[] Args = { "--output-format", "stream-json", "--verbose", "--input-format", "stream-json" };
    private static readonly string[] Ask =
    {
        "{\"type\":\"control_request\",\"request_id\":\"init\",\"request\":{\"subtype\":\"initialize\"}}",
        "{\"type\":\"control_request\",\"request_id\":\"usage\",\"request\":{\"subtype\":\"get_usage\"}}",
    };

    private readonly Action<JsonObject> _published;
    private readonly Action<LogKind, string> _log;
    private readonly DispatcherTimer _timer;
    private DateTime _lastRead = DateTime.MinValue;
    private bool _reading;
    private string _lastNote = "";

    /// <summary>The folder the reader's engine runs in — the session-registry row it writes there is no agent.</summary>
    public static string Folder => Path.Combine(Config.AppDir, "usage");

    /// <summary>True for a registry row's launch folder that is the reader's own.</summary>
    public static bool IsOwn(string cwd) => !string.IsNullOrEmpty(cwd) && Paths.Key(cwd) == Paths.Key(Folder);

    public UsageReader(Action<JsonObject> published, Action<LogKind, string> log, Dispatcher ui)
    {
        _published = published;
        _log = log;
        _timer = new DispatcherTimer(Every, DispatcherPriority.Background, (_, _) => Read(), ui);
        _timer.Start();
        Read();
    }

    /// <summary>A turn ended: read again unless the last reading is under a minute old.</summary>
    public void Nudge()
    {
        if (DateTime.UtcNow - _lastRead >= Soonest) Read();
    }

    // Caught in its own body — an async void's throw would reach no log.
    private async void Read()
    {
        if (!_reading)
        {
            _reading = true;
            _lastRead = DateTime.UtcNow;
            try
            {
                var engine = Engine();
                if (engine != null)
                {
                    Directory.CreateDirectory(Folder);
                    var line = await Task.Run(() => Platform.Processes.AskLines(engine, Folder, Args, Ask, IsAnswer, Answer));
                    var message = line == null ? null : Message(line, DateTime.Now);
                    if (message != null) _published(message);
                    Note(message == null ? "usage · no reading from the engine" : Summary(message));
                }
            }
            catch (Exception ex)
            {
                Diag.Warn("usage", ex);
                Note("usage · the engine did not start: " + ex.Message);
            }
            finally
            {
                _reading = false;
            }
        }
    }

    // The engine a live session runs — the same build and sign-in as the panel's; none while no session runs.
    private static string Engine() =>
        Platform.Processes.LivePids("claude").Select(Platform.Processes.ImagePath).FirstOrDefault(p => !string.IsNullOrEmpty(p));

    private static bool IsAnswer(string line) =>
        line.Contains("\"control_response\"", StringComparison.Ordinal) && line.Contains("\"request_id\":\"usage\"", StringComparison.Ordinal);

    // Logged only when it reads differently, so a steady plan adds no line every few minutes.
    private void Note(string line)
    {
        if (line != _lastNote)
        {
            _lastNote = line;
            _log(LogKind.Info, line);
        }
    }

    private static string Summary(JsonObject message) =>
        message["limits"] is JsonArray limits && limits.Count > 0
            ? "usage · " + string.Join(", ", limits.OfType<JsonObject>().Select(l => $"{Json.Str(l["kind"])} {Json.Int(l["percent"])}% {Json.Str(l["severity"])}"))
            : Json.True(message["available"]) ? "usage · no active limit" : "usage · the plan reports no limits";

    /// <summary>The shell's <c>usage</c> message off the engine's answer: whether the plan reports limits, and each active
    /// row as the server graded it — never graded here. Null when the answer is not a success.</summary>
    internal static JsonObject Message(string line, DateTime readAt)
    {
        JsonObject message = null;
        if (JsonNode.Parse(line)?["response"] is JsonObject outer && Json.Str(outer["subtype"]) == "success"
            && outer["response"] is JsonObject usage)
        {
            var limits = new JsonArray();
            if (usage["rate_limits"]?["limits"] is JsonArray rows)
                foreach (var row in rows.OfType<JsonObject>().Where(r => Json.True(r["is_active"])))
                    limits.Add(new JsonObject
                    {
                        ["kind"] = Json.Str(row["kind"]),
                        ["percent"] = Json.Int(row["percent"]),
                        ["severity"] = Json.Str(row["severity"]),
                        ["resetsAt"] = Json.Str(row["resets_at"]),
                        ["model"] = Json.Str(row["scope"]?["model"]?["display_name"]),
                    });
            message = new JsonObject
            {
                ["type"] = "usage",
                ["available"] = Json.True(usage["rate_limits_available"]) && usage["rate_limits"] is JsonObject,
                ["limits"] = limits,
                ["readAt"] = readAt.ToString("HH:mm"),
            };
        }
        return message;
    }
}
