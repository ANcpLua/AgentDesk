using System.Globalization;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace AgentDesk.Workspace;

public sealed record ObservedSession(string Id, string Project, string? Title, string? Model, DateTimeOffset LastWrite, long Bytes);

public sealed record ObservedEvent(string Kind, string? Time, string? Text, string? Model, IReadOnlyList<string> Tools, string? Operation);

public static class ObserveEndpoints
{
    private const int MaxText = 8000;
    private const int InitialTailBytes = 512 * 1024;
    private const int SummaryTailBytes = 256 * 1024;

    public static void MapObserve(this WebApplication app)
    {
        var api = app.MapGroup("/api/observe").WithTags("Observe");
        api.MapGet("/sessions", (int? limit) => TypedResults.Ok(ListSessions(ProjectsRoot(), Math.Clamp(limit ?? 12, 1, 50))))
            .WithName("ListObservedSessions").WithSummary("List the most recently written Claude Code chats.");
        api.MapGet("/stream", (string session, HttpContext context, TimeProvider timeProvider, CancellationToken ct) =>
            {
                var path = FindSession(ProjectsRoot(), session);
                if (path is null) return Results.NotFound();
                long? resume = long.TryParse(context.Request.Headers["Last-Event-ID"], CultureInfo.InvariantCulture, out var offset) ? offset : null;
                return TypedResults.ServerSentEvents(Tail(path, resume, timeProvider, ct));
            })
            .WithName("StreamObservedSession").WithSummary("Stream one chat's messages and queue operations as they are written.");
    }

    internal static string ProjectsRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");

    internal static string? FindSession(string root, string session)
    {
        // Only a GUID reaches the file system, so the query cannot name another path.
        if (!Guid.TryParse(session, out var id) || !Directory.Exists(root)) return null;
        return Directory.EnumerateFiles(root, $"{id:D}.jsonl", SearchOption.AllDirectories)
            .FirstOrDefault(path => !path.Contains($"{Path.DirectorySeparatorChar}subagents{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }

    internal static IReadOnlyList<ObservedSession> ListSessions(string root, int limit)
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root)
            .SelectMany(project => Directory.EnumerateFiles(project, "*.jsonl"))
            .Select(path => new FileInfo(path))
            .Where(file => Guid.TryParse(Path.GetFileNameWithoutExtension(file.Name), out _))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Take(limit)
            .Select(Summarize)
            .ToList();
    }

    private static ObservedSession Summarize(FileInfo file)
    {
        string? title = null, model = null;
        foreach (var line in ReadTailLines(file.FullName, SummaryTailBytes))
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (Text(root, "aiTitle") is { } aiTitle) title = aiTitle;
                if (Text(root, "type") == "assistant" && root.TryGetProperty("message", out var message)
                    && Text(message, "model") is { } used and not "<synthetic>") model = used;
            }
            catch (JsonException)
            {
                // The newest line may still be mid-write.
            }
        }
        return new(Path.GetFileNameWithoutExtension(file.Name), file.Directory?.Name ?? "", title, model,
            new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero), file.Length);
    }

    private static IEnumerable<string> ReadTailLines(string path, int bytes)
    {
        using var stream = OpenShared(path);
        var start = Math.Max(0, stream.Length - bytes);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (start > 0) reader.ReadLine();
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static async IAsyncEnumerable<SseItem<ObservedEvent>> Tail(
        string path, long? resumeOffset, TimeProvider timeProvider, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var position = resumeOffset ?? InitialPosition(path);
        var pending = new MemoryStream();
        var buffer = new byte[64 * 1024];
        var idle = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(400), timeProvider);
        do
        {
            var items = new List<SseItem<ObservedEvent>>();
            await using (var stream = OpenShared(path))
            {
                stream.Seek(position, SeekOrigin.Begin);
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    var from = 0;
                    for (var index = 0; index < read; index++)
                    {
                        if (buffer[index] != (byte)'\n') continue;
                        pending.Write(buffer, from, index - from);
                        from = index + 1;
                        var complete = position + index + 1;
                        if (Project(Encoding.UTF8.GetString(pending.GetBuffer(), 0, (int)pending.Length)) is { } observed)
                            items.Add(new SseItem<ObservedEvent>(observed, "entry")
                            {
                                EventId = complete.ToString(CultureInfo.InvariantCulture),
                                ReconnectionInterval = TimeSpan.FromSeconds(2)
                            });
                        pending.SetLength(0);
                    }
                    pending.Write(buffer, from, read - from);
                    position += read;
                }
            }
            foreach (var item in items) yield return item;
            // A comment-free heartbeat keeps proxies and the browser from treating a quiet chat as closed.
            if (items.Count == 0 && ++idle >= 40)
            {
                idle = 0;
                yield return new SseItem<ObservedEvent>(new("heartbeat", null, null, null, [], null), "heartbeat");
            }
            else if (items.Count > 0) idle = 0;
        } while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    private static long InitialPosition(string path)
    {
        using var stream = OpenShared(path);
        if (stream.Length <= InitialTailBytes) return 0;
        // Start on a line boundary so the first event is never half a line.
        stream.Seek(-InitialTailBytes, SeekOrigin.End);
        int next;
        while ((next = stream.ReadByte()) != -1 && next != '\n') { }
        return stream.Position;
    }

    /// <summary>Keeps what a person reads in a chat; tool results, thinking and request blobs never leave this method.</summary>
    internal static ObservedEvent? Project(string line)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(line); }
        catch (JsonException) { return null; }
        using (document)
        {
            var root = document.RootElement;
            var time = Text(root, "timestamp");
            switch (Text(root, "type"))
            {
                case "queue-operation":
                    return new("queue", time, Clip(Text(root, "content")), null, [], Text(root, "operation"));
                case "user" when !IsTrue(root, "isMeta") && !IsTrue(root, "isSidechain") && root.TryGetProperty("message", out var message):
                    var said = Clip(Combined(message, out _));
                    return string.IsNullOrWhiteSpace(said) ? null : new("user", time, said, null, [], null);
                case "assistant" when !IsTrue(root, "isSidechain") && root.TryGetProperty("message", out var reply):
                    var text = Clip(Combined(reply, out var tools));
                    return string.IsNullOrWhiteSpace(text) && tools.Count == 0 ? null : new("assistant", time, text, Text(reply, "model"), tools, null);
                default:
                    return null;
            }
        }
    }

    private static string? Combined(JsonElement message, out List<string> tools)
    {
        tools = [];
        if (!message.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;
        var text = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            switch (Text(block, "type"))
            {
                case "text": text.AppendLine(Text(block, "text")); break;
                case "tool_use" when Text(block, "name") is { } name: tools.Add(name); break;
            }
        }
        return text.ToString().Trim();
    }

    private static string? Clip(string? text) =>
        text is { Length: > MaxText } ? string.Concat(text.AsSpan(0, MaxText), " …") : text;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
