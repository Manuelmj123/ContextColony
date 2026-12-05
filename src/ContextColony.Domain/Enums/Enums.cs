namespace ContextColony.Domain.Enums;

public enum WorkspaceRole { Viewer = 0, Contributor = 1, Maintainer = 2, Admin = 3 }

public enum RepositoryProvider { Local = 0, GitHub = 1, AzureDevOps = 2, Git = 3 }

public enum RepositoryStatus { Pending = 0, Syncing = 1, Indexing = 2, Ready = 3, Error = 4 }

public enum CredentialKind { GitToken = 0, AiApiKey = 1, WebhookSecret = 2 }

public enum SymbolKind
{
    Module = 0, Class = 1, Interface = 2, Record = 3, Struct = 4, Enum = 5,
    Function = 6, Method = 7, Property = 8, Endpoint = 9, Table = 10, StoredProcedure = 11,
    View = 12, Event = 13, MessageContract = 14, Configuration = 15, Component = 16, Section = 17
}

public enum KnowledgeType
{
    Overview = 0, Architecture = 1, ApiContract = 2, BusinessRule = 3, Workflow = 4,
    Decision = 5, Convention = 6, KnownIssue = 7, Solution = 8, Dependency = 9,
    Integration = 10, Security = 11, Glossary = 12, DataModel = 13, Deployment = 14, Other = 15
}

/// <summary>Lifecycle state of a knowledge entry.</summary>
public enum KnowledgeStatus
{
    Proposed = 0,     // awaiting review (agent/human contribution not yet accepted)
    Active = 1,       // retrievable
    NeedsReview = 2,  // underlying evidence changed; still retrievable but flagged
    Outdated = 3,     // evidence gone/contradicted; not retrieved by default
    Rejected = 4,
    Superseded = 5,   // replaced by a newer revision/entry
    Merged = 6        // consolidated into another entry
}

/// <summary>Where a piece of knowledge came from. Drives trust.</summary>
public enum KnowledgeOrigin
{
    Extracted = 0,        // deterministic code analysis (highest trust)
    AiInferred = 1,       // LLM summarization/extraction
    AgentContributed = 2, // proposed by a coding agent via MCP
    HumanAuthored = 3     // written/edited by an engineer
}

public enum VerificationStatus { Unverified = 0, Verified = 1, Disputed = 2 }

public enum ConflictKind { Contradiction = 0, Duplicate = 1, Outdated = 2, Incorrect = 3 }

public enum ConflictStatus { Open = 0, Resolved = 1, Dismissed = 2 }

public enum GraphNodeKind
{
    Repository = 0, Service = 1, Endpoint = 2, Database = 3, Table = 4, StoredProcedure = 5,
    Topic = 6, ExternalService = 7, Package = 8, Infrastructure = 9, Contract = 10, Workflow = 11
}

public enum GraphEdgeKind
{
    Contains = 0, DependsOn = 1, Exposes = 2, Consumes = 3, Reads = 4, Writes = 5,
    Publishes = 6, Subscribes = 7, Calls = 8, Implements = 9, DeploysWith = 10, References = 11
}

public enum JobKind { FullIndex = 0, IncrementalIndex = 1, Consolidate = 2, Reevaluate = 3, EmbedBackfill = 4, Summarize = 5 }

public enum JobStatus { Queued = 0, Running = 1, Succeeded = 2, Failed = 3, Cancelled = 4 }

public enum JobTrigger { Manual = 0, Webhook = 1, Schedule = 2, Registration = 3, System = 4 }

public enum AgentKind { ClaudeCode = 0, Codex = 1, Other = 2 }

[Flags]
public enum AgentScopes { None = 0, Read = 1, Contribute = 2, Review = 4 }

public enum ActorType { User = 0, Agent = 1, System = 2, Anonymous = 3 }

public enum AiOperation { Embedding = 0, Summarization = 1, Extraction = 2, Rerank = 3 }

public enum GapStatus { Open = 0, Addressed = 1, Ignored = 2 }

/// <summary>How agent contributions are accepted into active knowledge.</summary>
public enum ReviewPolicy
{
    ManualReview = 0,        // every contribution waits for a human
    AutoAcceptWithEvidence = 1, // auto-accept if evidence references real indexed files
    AutoAcceptTrusted = 2    // auto-accept from agents with Review scope; others manual
}
