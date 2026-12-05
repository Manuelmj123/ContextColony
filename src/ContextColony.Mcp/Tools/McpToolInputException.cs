namespace ContextColony.Mcp.Tools;

/// <summary>A user-facing error (bad argument, missing permission, not found). Its message is returned to the agent verbatim.</summary>
public sealed class McpToolInputException(string message) : Exception(message);

/// <summary>What a tool produced: markdown for the agent plus telemetry used by the learning loop.</summary>
/// <param name="Markdown">The text returned to the agent.</param>
/// <param name="ResultCount">Number of items returned (for activity dashboards).</param>
/// <param name="KnowledgeIds">Knowledge entries that were served (retrieval counts / effectiveness).</param>
/// <param name="RetrievalQuery">If set, the retrieval is reported to the learning service (gap detection when nothing good was found).</param>
/// <param name="BestScore">Best relevance score among the returned knowledge.</param>
public sealed record ToolOutput(string Markdown, int ResultCount = 0, IReadOnlyList<Guid>? KnowledgeIds = null, string? RetrievalQuery = null, double BestScore = 0);
