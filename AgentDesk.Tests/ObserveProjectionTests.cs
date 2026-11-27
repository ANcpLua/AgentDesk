using AgentDesk.Workspace;

namespace AgentDesk.Tests;

[TestClass]
public sealed class ObserveProjectionTests
{
    [TestMethod]
    public void AssistantKeepsTextAndToolNamesButDropsThinking()
    {
        var observed = ObserveEndpoints.Project("""{"type":"assistant","timestamp":"t","message":{"model":"m","content":[{"type":"thinking","thinking":"secret"},{"type":"text","text":"hi"},{"type":"tool_use","name":"Bash","input":{"command":"rm x"}}]}}""");

        Assert.IsNotNull(observed);
        Assert.AreEqual("hi", observed.Text);
        Assert.AreEqual("m", observed.Model);
        CollectionAssert.AreEqual(new[] { "Bash" }, observed.Tools.ToArray());
    }

    private const string ToolResult = """{"type":"user","message":{"content":[{"type":"tool_result","content":"secret"}]}}""";
    private const string HarnessMetaMessage = """{"type":"user","isMeta":true,"message":{"content":"internal"}}""";
    private const string SubagentReply = """{"type":"assistant","isSidechain":true,"message":{"content":"subagent"}}""";
    private const string ApiRequestBlob = """{"type":"api-request-blob","body":"secret"}""";
    private const string LineStillBeingWritten = """{"type":"user","message":""";

    [TestMethod]
    [DataRow(ToolResult, DisplayName = nameof(ToolResult))]
    [DataRow(HarnessMetaMessage, DisplayName = nameof(HarnessMetaMessage))]
    [DataRow(SubagentReply, DisplayName = nameof(SubagentReply))]
    [DataRow(ApiRequestBlob, DisplayName = nameof(ApiRequestBlob))]
    [DataRow(LineStillBeingWritten, DisplayName = nameof(LineStillBeingWritten))]
    public void EntriesAPersonDoesNotReadAreDropped(string line) =>
        Assert.IsNull(ObserveEndpoints.Project(line));

    [TestMethod]
    public void QueueOperationKeepsItsOperationAndContent()
    {
        var observed = ObserveEndpoints.Project("""{"type":"queue-operation","operation":"enqueue","content":"next"}""");

        Assert.IsNotNull(observed);
        Assert.AreEqual("queue", observed.Kind);
        Assert.AreEqual("enqueue", observed.Operation);
        Assert.AreEqual("next", observed.Text);
    }

    [TestMethod]
    public async Task TailDeliversLinesAppendedAfterItStartedAndHoldsBackPartialOnes()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "{\"type\":\"queue-operation\",\"operation\":\"enqueue\",\"content\":\"old\"}\n");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var tail = ObserveEndpoints.Tail(path, null, TimeProvider.System, timeout.Token).GetAsyncEnumerator(timeout.Token);

            Assert.IsTrue(await tail.MoveNextAsync());
            Assert.AreEqual("old", tail.Current.Data.Text);

            await File.AppendAllTextAsync(path, "{\"type\":\"queue-operation\",\"operation\":\"enqueue\",");
            await File.AppendAllTextAsync(path, "\"content\":\"new\"}\n");

            Assert.IsTrue(await tail.MoveNextAsync());
            Assert.AreEqual("new", tail.Current.Data.Text);
            Assert.AreEqual(new FileInfo(path).Length.ToString(System.Globalization.CultureInfo.InvariantCulture), tail.Current.EventId);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    [DataRow("../../etc/passwd")]
    [DataRow("not-a-guid")]
    public void OnlyGuidsReachTheFileSystem(string session) =>
        Assert.IsNull(ObserveEndpoints.FindSession(Path.GetTempPath(), session));
}
