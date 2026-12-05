// API types mirroring the backend C# contracts (ContextColony.Application.Contracts, Application.AI,
// Domain.Enums and the jsonb entity types). JSON is camelCase, enums are strings, dates ISO-8601,
// DateOnly as "yyyy-MM-dd". Keep this file in sync with docs/internal/TEAM_PLAN.md.

export type Guid = string
export type IsoDate = string // ISO-8601 DateTimeOffset
export type DateOnly = string // yyyy-MM-dd

// ---------------------------------------------------------------- enums (Domain.Enums)

export type WorkspaceRole = 'Viewer' | 'Contributor' | 'Maintainer' | 'Admin'
export const WORKSPACE_ROLES: WorkspaceRole[] = ['Viewer', 'Contributor', 'Maintainer', 'Admin']

export type RepositoryProvider = 'Local' | 'GitHub' | 'AzureDevOps' | 'Git'
export const REPOSITORY_PROVIDERS: RepositoryProvider[] = ['Local', 'GitHub', 'AzureDevOps', 'Git']

export type RepositoryStatus = 'Pending' | 'Syncing' | 'Indexing' | 'Ready' | 'Error'

export type CredentialKind = 'GitToken' | 'AiApiKey' | 'WebhookSecret'
export const CREDENTIAL_KINDS: CredentialKind[] = ['GitToken', 'AiApiKey', 'WebhookSecret']

export type SymbolKind =
  | 'Module' | 'Class' | 'Interface' | 'Record' | 'Struct' | 'Enum'
  | 'Function' | 'Method' | 'Property' | 'Endpoint' | 'Table' | 'StoredProcedure'
  | 'View' | 'Event' | 'MessageContract' | 'Configuration' | 'Component' | 'Section'
export const SYMBOL_KINDS: SymbolKind[] = [
  'Module', 'Class', 'Interface', 'Record', 'Struct', 'Enum', 'Function', 'Method', 'Property', 'Endpoint',
  'Table', 'StoredProcedure', 'View', 'Event', 'MessageContract', 'Configuration', 'Component', 'Section',
]

export type KnowledgeType =
  | 'Overview' | 'Architecture' | 'ApiContract' | 'BusinessRule' | 'Workflow'
  | 'Decision' | 'Convention' | 'KnownIssue' | 'Solution' | 'Dependency'
  | 'Integration' | 'Security' | 'Glossary' | 'DataModel' | 'Deployment' | 'Other'
export const KNOWLEDGE_TYPES: KnowledgeType[] = [
  'Overview', 'Architecture', 'ApiContract', 'BusinessRule', 'Workflow', 'Decision', 'Convention', 'KnownIssue',
  'Solution', 'Dependency', 'Integration', 'Security', 'Glossary', 'DataModel', 'Deployment', 'Other',
]

export type KnowledgeStatus = 'Proposed' | 'Active' | 'NeedsReview' | 'Outdated' | 'Rejected' | 'Superseded' | 'Merged'
export const KNOWLEDGE_STATUSES: KnowledgeStatus[] = ['Proposed', 'Active', 'NeedsReview', 'Outdated', 'Rejected', 'Superseded', 'Merged']

export type KnowledgeOrigin = 'Extracted' | 'AiInferred' | 'AgentContributed' | 'HumanAuthored'
export const KNOWLEDGE_ORIGINS: KnowledgeOrigin[] = ['Extracted', 'AiInferred', 'AgentContributed', 'HumanAuthored']

export type VerificationStatus = 'Unverified' | 'Verified' | 'Disputed'
export const VERIFICATION_STATUSES: VerificationStatus[] = ['Unverified', 'Verified', 'Disputed']

export type ConflictKind = 'Contradiction' | 'Duplicate' | 'Outdated' | 'Incorrect'
export const CONFLICT_KINDS: ConflictKind[] = ['Contradiction', 'Duplicate', 'Outdated', 'Incorrect']

export type ConflictStatus = 'Open' | 'Resolved' | 'Dismissed'

export type GraphNodeKind =
  | 'Repository' | 'Service' | 'Endpoint' | 'Database' | 'Table' | 'StoredProcedure'
  | 'Topic' | 'ExternalService' | 'Package' | 'Infrastructure' | 'Contract' | 'Workflow'
export const GRAPH_NODE_KINDS: GraphNodeKind[] = [
  'Repository', 'Service', 'Endpoint', 'Database', 'Table', 'StoredProcedure', 'Topic', 'ExternalService',
  'Package', 'Infrastructure', 'Contract', 'Workflow',
]

export type GraphEdgeKind =
  | 'Contains' | 'DependsOn' | 'Exposes' | 'Consumes' | 'Reads' | 'Writes'
  | 'Publishes' | 'Subscribes' | 'Calls' | 'Implements' | 'DeploysWith' | 'References'

export type JobKind = 'FullIndex' | 'IncrementalIndex' | 'Consolidate' | 'Reevaluate' | 'EmbedBackfill' | 'Summarize'
export type JobStatus = 'Queued' | 'Running' | 'Succeeded' | 'Failed' | 'Cancelled'
export type JobTrigger = 'Manual' | 'Webhook' | 'Schedule' | 'Registration' | 'System'

export type AgentKind = 'ClaudeCode' | 'Codex' | 'Other'
export const AGENT_KINDS: AgentKind[] = ['ClaudeCode', 'Codex', 'Other']

/** AgentScopes is a [Flags] enum on the server; the REST API exposes it as a string array. */
export type AgentScope = 'Read' | 'Contribute' | 'Review'
export const AGENT_SCOPES: AgentScope[] = ['Read', 'Contribute', 'Review']

export type ActorType = 'User' | 'Agent' | 'System' | 'Anonymous'

export type AiOperation = 'Embedding' | 'Summarization' | 'Extraction' | 'Rerank'
export const AI_OPERATIONS: AiOperation[] = ['Embedding', 'Summarization', 'Extraction', 'Rerank']

export type GapStatus = 'Open' | 'Addressed' | 'Ignored'

export type ReviewPolicy = 'ManualReview' | 'AutoAcceptWithEvidence' | 'AutoAcceptTrusted'
export const REVIEW_POLICIES: ReviewPolicy[] = ['ManualReview', 'AutoAcceptWithEvidence', 'AutoAcceptTrusted']

// ---------------------------------------------------------------- jsonb entity types

export interface WorkspaceSettings {
  reviewPolicy: ReviewPolicy
  autoAcceptMinConfidence: number
  defaultContextTokenBudget: number
  telemetryRetentionDays: number
  rejectedKnowledgeRetentionDays: number
  allowSourceToExternalProviders: boolean
  consolidationIntervalMinutes: number
}

export interface IndexingPolicy {
  includeGlobs: string[]
  excludeGlobs: string[]
  maxFileSizeKb: number
  autoSync: boolean
  syncIntervalMinutes: number
  secretDetection: boolean
  aiSummaries: boolean
}

export const DEFAULT_INDEXING_POLICY: IndexingPolicy = {
  includeGlobs: [],
  excludeGlobs: [
    '**/node_modules/**', '**/bin/**', '**/obj/**', '**/dist/**', '**/build/**', '**/.git/**',
    '**/vendor/**', '**/*.min.js', '**/*.lock', '**/package-lock.json', '**/.venv/**', '**/__pycache__/**',
  ],
  maxFileSizeKb: 512,
  autoSync: true,
  syncIntervalMinutes: 30,
  secretDetection: true,
  aiSummaries: false,
}

export interface RepositoryProfile {
  summary: string | null
  purpose: string | null
  architectureStyle: string | null
  languages: Record<string, number>
  frameworks: string[]
  entryPoints: string[]
  configFiles: string[]
  packages: string[]
  providesPackages: string[]
  databases: string[]
  externalIntegrations: string[]
  endpointCount: number
  hasDockerfile: boolean
  readme: string[]
}

// ---------------------------------------------------------------- setup & auth

export interface SetupStatus {
  needsSetup: boolean
  version: string
}

export interface SetupRequest {
  email: string
  password: string
  displayName: string
  workspaceName: string
}

export interface LoginRequest {
  email: string
  password: string
}

export interface MeUser {
  id: Guid
  email: string
  displayName: string
  isAdmin: boolean
}

export interface MeWorkspace {
  id: Guid
  name: string
  slug: string
  role: WorkspaceRole
}

export interface MeDto {
  user: MeUser
  workspaces: MeWorkspace[]
}

// ---------------------------------------------------------------- system & settings

export interface SystemInfo {
  version: string
  publicUrl: string
  mcpUrl: string
  workersEnabled: boolean
  stdioCommand: string
}

/** builtin | ollama | openai | azure-openai | anthropic | gemini | openai-compatible | none */
export type AiProviderName =
  | 'builtin' | 'ollama' | 'openai' | 'azure-openai' | 'anthropic' | 'gemini' | 'openai-compatible' | 'none'

export interface AiProviderConfig {
  provider: AiProviderName | string
  model: string
  endpoint: string | null
  credentialId: Guid | null
  apiKeyEnvVar: string | null
  dimensions: number | null
  apiVersion: string | null
  inputCostPerMillion: number
  outputCostPerMillion: number
}

export interface AiSettings {
  embedding: AiProviderConfig
  summarization: AiProviderConfig
  extraction: AiProviderConfig
  rerank: AiProviderConfig
  monthlyBudgetUsd: number
  maxConcurrency: number
  cacheEnabled: boolean
  embeddingBatchSize: number
}

export interface AiTestRequest {
  operation: AiOperation
  config: AiProviderConfig
}

export interface AiTestResult {
  ok: boolean
  message: string
}

export interface AiUsageByDay {
  day: DateOnly
  operation: string
  inputTokens: number
  outputTokens: number
  costUsd: number
}

export interface AiUsageSummary {
  monthToDateCostUsd: number
  monthlyBudgetUsd: number
  monthInputTokens: number
  monthOutputTokens: number
  cacheHits: number
  daily: AiUsageByDay[]
}

export interface CredentialDto {
  id: Guid
  workspaceId: Guid | null
  name: string
  kind: CredentialKind
  hint: string | null
  createdAt: IsoDate
}

export interface CreateCredentialRequest {
  name: string
  kind: CredentialKind
  value: string
  workspaceId?: Guid | null
}

export interface UserDto {
  id: Guid
  email: string
  displayName: string
  isAdmin: boolean
  createdAt: IsoDate
  lastLoginAt: IsoDate | null
}

// ---------------------------------------------------------------- workspaces

export interface WorkspaceDto {
  id: Guid
  name: string
  slug: string
  description: string | null
  role: WorkspaceRole
  settings: WorkspaceSettings
  createdAt: IsoDate
}

export interface CreateWorkspaceRequest {
  name: string
  description?: string | null
}

export interface UpdateWorkspaceRequest {
  name: string
  description: string | null
  settings: WorkspaceSettings
}

export interface MemberDto {
  userId: Guid
  email: string
  displayName: string
  role: WorkspaceRole
}

export interface AddMemberRequest {
  email: string
  displayName?: string | null
  password?: string | null
  role: WorkspaceRole
}

export interface AuditEntryDto {
  id: Guid
  actorType: ActorType | string
  actor: string
  action: string
  targetType: string | null
  targetId: string | null
  details: unknown
  createdAt: IsoDate
}

// ---------------------------------------------------------------- overview

export interface TimeSeriesPointDto {
  day: DateOnly
  value: number
}

export interface IndexingHealthDto {
  repositoryId: Guid
  name: string
  status: RepositoryStatus
  lastIndexedAt: IsoDate | null
  freshnessHours: number | null
  lastError: string | null
}

export interface OverviewStatsDto {
  repositories: number
  readyRepositories: number
  agents: number
  activeAgents24h: number
  files: number
  symbols: number
  knowledgeEntries: number
  knowledgeByStatus: Record<string, number>
  crossRepoRelationships: number
  graphNodes: number
  graphEdges: number
  openConflicts: number
  pendingReview: number
  retrievals24h: number
  retrievals7d: number
  tokensServed7d: number
  aiCostMonthUsd: number
  aiBudgetUsd: number
  indexingHealth: IndexingHealthDto[]
  knowledgeGrowth: TimeSeriesPointDto[]
  contributions: TimeSeriesPointDto[]
  retrievalActivity: TimeSeriesPointDto[]
  recentJobs: JobDto[]
}

export interface SystemOverviewDto {
  workspaceId: Guid
  workspaceName: string
  repositories: RepositorySummaryDto[]
  relationships: RelationshipDto[]
  knowledgeByType: Record<string, number>
  keyKnowledge: KnowledgeHitDto[]
  markdown: string
}

// ---------------------------------------------------------------- repositories

export interface RepositorySummaryDto {
  id: Guid
  name: string
  provider: RepositoryProvider
  source: string
  branch: string
  status: RepositoryStatus
  summary: string | null
  purpose: string | null
  languages: Record<string, number>
  frameworks: string[]
  fileCount: number
  symbolCount: number
  lastIndexedCommit: string | null
  lastIndexedAt: IsoDate | null
  lastError: string | null
}

export interface CreateRepositoryRequest {
  name: string
  provider: RepositoryProvider
  source: string
  branch?: string | null
  token?: string | null
  credentialId?: Guid | null
  policy?: IndexingPolicy | null
}

export interface UpdateRepositoryRequest {
  branch?: string | null
  policy?: IndexingPolicy | null
  token?: string | null
  credentialId?: Guid | null
}

export interface RepositoryDetailDto {
  repository: RepositorySummaryDto
  profile: RepositoryProfile
  policy: IndexingPolicy
  webhookUrl: string | null
  hasWebhookSecret: boolean
  recentJobs: JobDto[]
  relationships: RelationshipDto[]
}

export interface WebhookSecretDto {
  secret: string
  url: string
}

export interface SourceFileDto {
  id: Guid
  path: string
  language: string
  sizeBytes: number
  lineCount: number
  commitSha: string
  secretsRedacted: boolean
  indexedAt: IsoDate
}

export interface SymbolRowDto {
  id: Guid
  kind: SymbolKind
  name: string
  fullyQualifiedName: string
  filePath: string
  startLine: number
  endLine: number
  signature: string | null
}

export interface PagedResult<T> {
  items: T[]
  total: number
  page: number
  pageSize: number
}

export interface EndpointDto {
  symbolId: Guid
  repositoryId: Guid
  repositoryName: string
  method: string
  route: string
  filePath: string
  line: number
  handler: string | null
  signature: string | null
  requestTypes: string[]
  responseTypes: string[]
  consumerRepositories: string[]
}

export interface DependencyDto {
  name: string
  kind: string
  version: string | null
  providedByRepository: string | null
  evidence: string[]
}

export interface DependenciesDto {
  repositoryId: Guid
  repositoryName: string
  packages: DependencyDto[]
  dependsOn: RelationshipDto[]
  dependents: RelationshipDto[]
  databases: string[]
  externalServices: string[]
  markdown: string
}

export interface RepositoryContextDto {
  repository: RepositorySummaryDto
  entryPoints: string[]
  configFiles: string[]
  endpoints: EndpointDto[]
  dependencies: DependenciesDto
  knowledge: KnowledgeHitDto[]
  markdown: string
}

// ---------------------------------------------------------------- jobs

export interface JobDto {
  id: Guid
  repositoryId: Guid | null
  repositoryName: string | null
  kind: JobKind
  status: JobStatus
  trigger: JobTrigger
  progress: number // 0..100
  message: string | null
  error: string | null
  attempts: number
  stats: Record<string, unknown> | null
  createdAt: IsoDate
  startedAt: IsoDate | null
  completedAt: IsoDate | null
}

export interface ConsolidationResultDto {
  duplicatesMerged: number
  conflictsDetected: number
  markedOutdated: number
  reverified: number
  rankUpdated: number
  gapsDetected: number
  notes: string[]
}

// ---------------------------------------------------------------- graph & impact

export interface GraphNodeDto {
  id: Guid
  key: string
  kind: GraphNodeKind
  name: string
  repositoryId: Guid | null
  repositoryName: string | null
  metadata: Record<string, string>
  degree: number
}

export interface GraphEdgeDto {
  id: Guid
  source: Guid
  target: Guid
  kind: GraphEdgeKind
  confidence: number
  evidence: string | null
  evidenceFilePath: string | null
  producedByRepositoryId: Guid | null
  crossRepository: boolean
}

export interface GraphDto {
  nodes: GraphNodeDto[]
  edges: GraphEdgeDto[]
}

export interface GraphQueryParams {
  repositoryIds?: Guid[]
  kinds?: GraphNodeKind[]
  search?: string
  repositoryLevelOnly?: boolean
}

export interface RelationshipDto {
  sourceRepositoryId: Guid
  sourceRepositoryName: string
  targetRepositoryId: Guid
  targetRepositoryName: string
  kind: string
  via: string
  confidence: number
  evidence: string[]
}

export interface ImpactRequest {
  target: string
  changeDescription?: string | null
  repository?: string | null
  maxDepth?: number
}

export interface ImpactItemDto {
  nodeKey: string
  name: string
  kind: GraphNodeKind
  repositoryId: Guid | null
  repositoryName: string | null
  depth: number
  path: string
  evidenceFilePath: string | null
}

export interface AffectedRepositoryDto {
  id: Guid
  name: string
  score: number
  reason: string
}

export interface ImpactDto {
  target: string
  matchedNodes: GraphNodeDto[]
  impacted: ImpactItemDto[]
  affectedRepositories: AffectedRepositoryDto[]
  riskLevel: string
  relatedKnowledge: KnowledgeHitDto[]
  relatedCode: CodeHitDto[]
  markdown: string
}

// ---------------------------------------------------------------- knowledge

export interface EvidenceDto {
  repositoryId: Guid | null
  repositoryName: string | null
  filePath: string | null
  commitSha: string | null
  startLine: number | null
  endLine: number | null
  excerpt: string | null
  url: string | null
  verified: boolean
  capturedAt: IsoDate
}

export interface KnowledgeSummaryDto {
  id: Guid
  type: KnowledgeType
  title: string
  content: string
  tags: string[]
  status: KnowledgeStatus
  origin: KnowledgeOrigin
  verification: VerificationStatus
  confidence: number // 0..1
  repositoryId: Guid | null
  repositoryName: string | null
  version: number
  createdBy: string
  createdByType: ActorType
  createdAt: IsoDate
  updatedAt: IsoDate
  retrievalCount: number
  usefulCount: number
  notUsefulCount: number
  rankBoost: number
  evidence: EvidenceDto[]
}

export interface KnowledgeRevisionDto {
  version: number
  title: string
  content: string
  status: KnowledgeStatus
  verification: VerificationStatus
  confidence: number
  changedBy: string
  changeReason: string | null
  createdAt: IsoDate
}

export interface FeedbackDto {
  id: Guid
  knowledgeEntryId: Guid | null
  helpful: boolean
  comment: string | null
  actor: string
  actorType: ActorType
  createdAt: IsoDate
}

export interface ConflictDto {
  id: Guid
  knowledgeEntryId: Guid
  knowledgeTitle: string | null
  otherEntryId: Guid | null
  otherTitle: string | null
  kind: ConflictKind
  status: ConflictStatus
  description: string
  reportedBy: string
  resolution: string | null
  createdAt: IsoDate
  resolvedAt: IsoDate | null
}

export interface KnowledgeDetailDto {
  entry: KnowledgeSummaryDto
  revisions: KnowledgeRevisionDto[]
  related: KnowledgeSummaryDto[]
  conflicts: ConflictDto[]
  feedback: FeedbackDto[]
}

export interface GapDto {
  id: Guid
  query: string
  occurrences: number
  bestScore: number
  status: GapStatus
  lastSeenAt: IsoDate
}

export interface KnowledgeListParams {
  query?: string
  types?: KnowledgeType[]
  statuses?: KnowledgeStatus[]
  repositoryId?: Guid
  page?: number
  pageSize?: number
}

export interface EvidenceInput {
  repository?: string | null
  filePath?: string | null
  startLine?: number | null
  endLine?: number | null
  excerpt?: string | null
  url?: string | null
  commitSha?: string | null
}

export interface ProposeKnowledgeRequest {
  type: KnowledgeType
  title: string
  content: string
  tags?: string[] | null
  repository?: string | null
  evidence?: EvidenceInput[] | null
  confidence?: number | null
  updatesEntryId?: Guid | null
}

export interface ProposeKnowledgeResult {
  id: Guid
  status: KnowledgeStatus
  message: string
  duplicateOfId: Guid | null
  validationWarnings: string[] | null
}

export interface EditKnowledgeRequest {
  title: string
  content: string
  tags: string[] | null
  type: KnowledgeType | null
  reason: string | null
}

export type ReviewAction = 'approve' | 'reject' | 'verify' | 'dispute' | 'invalidate' | 'restore'

export interface ReviewRequest {
  action: ReviewAction
  reason?: string | null
}

export interface KnowledgeFeedbackRequest {
  helpful: boolean
  comment?: string | null
}

export interface ConflictReportRequest {
  knowledgeEntryId: Guid
  kind: ConflictKind
  description: string
  otherEntryId?: Guid | null
}

export type ResolveConflictAction = 'keep-both' | 'keep-entry' | 'keep-other' | 'merge' | 'dismiss'

export interface ResolveConflictRequest {
  resolution: string
  action: ResolveConflictAction
}

export interface LearningTimelineItemDto {
  at: IsoDate
  kind: string
  title: string
  actor: string | null
  knowledgeEntryId: Guid | null
  details: string | null
}

export interface LearningStatsDto {
  proposedPending: number
  activeEntries: number
  verified: number
  outdated: number
  openConflicts: number
  resolvedConflicts: number
  openGaps: number
  agentContributions30d: number
  helpfulRatio30d: number
  retrievals30d: number
  knowledgeGrowth: TimeSeriesPointDto[]
  feedbackHelpful: TimeSeriesPointDto[]
  feedbackUnhelpful: TimeSeriesPointDto[]
}

// ---------------------------------------------------------------- search / playground

export interface CodeSearchBody {
  query: string
  limit?: number
  kinds?: SymbolKind[]
  languages?: string[]
  repositoryIds?: Guid[]
}

export interface CodeHitDto {
  symbolId: Guid
  repositoryId: Guid
  repositoryName: string
  filePath: string
  kind: SymbolKind
  name: string
  fullyQualifiedName: string
  signature: string | null
  startLine: number
  endLine: number
  snippet: string
  summary: string | null
  score: number
  commitSha: string
  matchReasons: string[]
}

export interface KnowledgeSearchBody {
  query: string
  limit?: number
  types?: KnowledgeType[]
  includeProposed?: boolean
  includeOutdated?: boolean
}

export interface KnowledgeHitDto {
  knowledge: KnowledgeSummaryDto
  score: number
  matchReasons: string[]
}

export interface TaskContextRequest {
  task: string
  repositoryHints?: string[] | null
  fileHints?: string[] | null
  maxTokens?: number | null
}

export interface TaskContextDto {
  task: string
  affectedRepositories: AffectedRepositoryDto[]
  relevantCode: CodeHitDto[]
  knowledge: KnowledgeHitDto[]
  conventions: KnowledgeHitDto[]
  priorSolutions: KnowledgeHitDto[]
  decisions: KnowledgeHitDto[]
  knownIssues: KnowledgeHitDto[]
  relationships: RelationshipDto[]
  warnings: string[]
  estimatedTokens: number
  markdown: string
}

// ---------------------------------------------------------------- agents

export interface AgentDto {
  id: Guid
  name: string
  kind: AgentKind
  keyPrefix: string
  scopes: AgentScope[]
  repositoryAllowList: Guid[]
  revoked: boolean
  createdAt: IsoDate
  lastSeenAt: IsoDate | null
  invocations7d: number
  contributions: number
}

export interface CreateAgentRequest {
  name: string
  kind: AgentKind
  scopes: AgentScope[]
  repositoryAllowList?: Guid[]
}

export interface UpdateAgentRequest {
  name?: string
  scopes?: AgentScope[]
  repositoryAllowList?: Guid[]
}

export interface CreateAgentResult {
  agent: AgentDto
  apiKey: string
}

export interface ToolInvocationDto {
  id: Guid
  agentId: Guid | null
  agentName: string | null
  channel: string
  tool: string
  arguments: string | null
  resultCount: number
  estimatedTokens: number
  durationMs: number
  success: boolean
  error: string | null
  createdAt: IsoDate
}

export interface ToolUsageDto {
  tool: string
  count: number
  avgDurationMs: number
  avgTokens: number
}

export interface AgentSetupDto {
  claudeCodeHttp: string
  claudeCodeStdio: string
  codexToml: string
  mcpJson: string
  claudeMd: string
}

/** Placeholder the server puts into setup snippets where the API key goes. */
export const API_KEY_PLACEHOLDER = '<YOUR_API_KEY>'

// ---------------------------------------------------------------- realtime

export type ColonyEventType =
  | 'job.updated'
  | 'repository.updated'
  | 'knowledge.changed'
  | 'conflict.changed'
  | 'agent.activity'
  | 'stats.changed'

export interface ColonyEvent {
  type: ColonyEventType | string
  workspaceId: Guid | null
  payload: unknown
  at: IsoDate
}

// ---------------------------------------------------------------- errors

/** RFC 7807 problem details (+ ASP.NET validation `errors`). */
export interface ProblemDetails {
  type?: string
  title?: string
  status?: number
  detail?: string
  instance?: string
  errors?: Record<string, string[]>
}
