using ContextColony.Domain.Enums;

namespace ContextColony.Infrastructure.Knowledge;

/// <summary>
/// Ranking design (pure functions, unit tested).
/// <para>
/// <b>Why Reciprocal Rank Fusion?</b> Each retrieval channel (full-text, identifier, vector, tags) produces scores
/// on incomparable scales (ts_rank_cd, trigram similarity, cosine). RRF ignores raw scores and only uses rank
/// positions: score = Σ weight_c / (k + rank_c). Items found by several channels rise to the top; k≈60 damps the
/// advantage of a single #1 position. It is robust, tuning-free and the standard way to fuse hybrid search.
/// </para>
/// <para>
/// <b>Why also an absolute "strength"?</b> RRF is relative: the best of a bad bunch still scores well. To let callers
/// detect weak results (knowledge-gap detection) the final score blends the normalized RRF with the strongest raw
/// channel signal (exact identifier hit, high cosine, strong text rank), then applies learned and trust multipliers
/// and is clamped to 0..1.
/// </para>
/// <para>
/// <b>Trust model.</b> Deterministically extracted facts and human-authored entries are trusted most; agent
/// contributions less; LLM inferences least. Verified ×1.1, Disputed ×0.6 (trust breaks ties; it must not override relevance); NeedsReview ×0.8. Feedback learns a
/// bounded <c>rank_boost</c> (0.5..1.5) so useful entries surface more and misleading ones sink — learning through
/// retrieval, not fine-tuning.
/// </para>
/// </summary>
public static class RankingMath
{
    public const double RrfK = 60;

    /// <param name="Counted">
    /// Whether this channel counts toward the normalization maximum even when it found nothing. A channel that was
    /// attempted but came back empty (e.g. full-text for a query with keywords) is evidence of weak relevance: counting
    /// it stops a lone semantic nearest neighbour of a nonsense query from scoring as a perfect match. Optional
    /// channels (tags, or semantic when no vectors exist) only count when they return something.
    /// </param>
    public sealed record Channel(string Name, IReadOnlyList<Guid> Ranked, double Weight, bool Counted = true);

    public sealed class Fused
    {
        public double Rrf;
        public readonly HashSet<string> Reasons = [];
    }

    /// <summary>Reciprocal rank fusion. Returns per-id fused score and the channels that found it.</summary>
    public static Dictionary<Guid, Fused> Rrf(IEnumerable<Channel> channels, double k = RrfK)
    {
        var result = new Dictionary<Guid, Fused>();
        foreach (var c in channels)
        {
            for (var i = 0; i < c.Ranked.Count; i++)
            {
                if (!result.TryGetValue(c.Ranked[i], out var f)) result[c.Ranked[i]] = f = new Fused();
                if (f.Reasons.Add(c.Name)) f.Rrf += c.Weight / (k + i + 1);
            }
        }
        return result;
    }

    /// <summary>The best achievable fused score (rank 1 in every counted or non-empty channel), used to normalize to 0..1.</summary>
    public static double MaxRrf(IEnumerable<Channel> channels, double k = RrfK) =>
        channels.Where(c => c.Counted || c.Ranked.Count > 0).Sum(c => c.Weight / (k + 1));

    /// <summary>Blend relative (RRF) and absolute (raw strength 0..1) relevance.</summary>
    public static double Blend(double rrf, double maxRrf, double strength)
    {
        var rel = maxRrf <= 0 ? 0 : Math.Min(1, rrf / maxRrf);
        return 0.55 * rel + 0.45 * Math.Clamp(strength, 0, 1);
    }

    /// <summary>Map ts_rank_cd (normalization 32 → 0..1, typically small) to a 0..1 strength.</summary>
    public static double FullTextStrength(double rank) => Math.Clamp(rank * 2.5, 0, 1);

    /// <summary>Map cosine similarity to a strength; the hashing model's unrelated texts sit near 0, related ≥0.3.</summary>
    public static double SemanticStrength(double cosine) => Math.Clamp((cosine - 0.12) / 0.55, 0, 1);

    /// <summary>
    /// Learned rank boost: Laplace-smoothed helpfulness p = (useful+1)/(useful+notUseful+2), scaled so p=0.5 → 1.0,
    /// bounded to [0.5, 1.5], plus a small capped bonus for being retrieved often. Mirrors the SQL in ConsolidationService.
    /// </summary>
    public static double RankBoost(int useful, int notUseful, int retrievals)
    {
        var p = (useful + 1.0) / (useful + notUseful + 2.0);
        var b = Math.Clamp(p * 2.0, 0.5, 1.5);
        var usage = Math.Min(0.1, Math.Log10(1 + Math.Max(0, retrievals)) * 0.03);
        return Math.Round(Math.Clamp(b + usage, 0.5, 1.5), 4);
    }

    public static double VerificationFactor(VerificationStatus v) => v switch
    {
        VerificationStatus.Verified => 1.1,
        VerificationStatus.Disputed => 0.6,
        _ => 1.0,
    };

    public static double OriginFactor(KnowledgeOrigin o) => o switch
    {
        KnowledgeOrigin.Extracted => 1.0,
        KnowledgeOrigin.HumanAuthored => 1.0,
        KnowledgeOrigin.AgentContributed => 0.9,
        KnowledgeOrigin.AiInferred => 0.8,
        _ => 0.8,
    };

    public static double StatusFactor(KnowledgeStatus s) => s switch
    {
        KnowledgeStatus.Active => 1.0,
        KnowledgeStatus.NeedsReview => 0.8,
        KnowledgeStatus.Proposed => 0.7,
        KnowledgeStatus.Outdated => 0.5,
        _ => 0.4,
    };

    /// <summary>Gentle freshness decay: 1.0 when just validated, → 0.85 for very old entries (half-life ≈ 4 months).</summary>
    public static double Freshness(double ageDays) => 0.85 + 0.15 * Math.Exp(-Math.Max(0, ageDays) / 180.0);

    /// <summary>All knowledge multipliers combined (bounded so a single factor can't dominate relevance).</summary>
    public static double KnowledgeMultiplier(double rankBoost, VerificationStatus v, KnowledgeOrigin o, KnowledgeStatus s, double confidence, double ageDays) =>
        Math.Clamp(rankBoost, 0.5, 1.5) * VerificationFactor(v) * OriginFactor(o) * StatusFactor(s) * (0.7 + 0.3 * Math.Clamp(confidence, 0, 1)) * Freshness(ageDays);

    public static double SymbolKindFactor(SymbolKind k) => k switch
    {
        SymbolKind.Endpoint => 1.1,
        SymbolKind.Class or SymbolKind.Interface or SymbolKind.Record => 1.05,
        SymbolKind.Table or SymbolKind.Event or SymbolKind.MessageContract => 1.05,
        SymbolKind.Property => 0.9,
        _ => 1.0,
    };

    /// <summary>
    /// Final 0..1 score. Multipliers may push the product above 1; a hard clamp would turn every strong hit into a tie
    /// at 1.00, so above a knee of 0.8 the score is compressed smoothly (monotonic, never reaches 1). Below the knee
    /// it is unchanged, so fixed thresholds such as gap detection (0.35) keep their meaning.
    /// </summary>
    public static double Final(double blended, double multiplier)
    {
        const double knee = 0.8;
        var x = Math.Max(0, blended * multiplier);
        var y = x <= knee ? x : knee + (1 - knee) * (1 - Math.Exp(-(x - knee) / (1 - knee)));
        return Math.Round(Math.Min(y, 0.9999), 4);
    }

    /// <summary>Diversity penalty: each additional result from the same file/group is discounted (MMR-style).</summary>
    public static double DiversityPenalty(int alreadySelectedFromGroup) => Math.Pow(0.8, alreadySelectedFromGroup);
}

/// <summary>An item competing for space in a token-budgeted context.</summary>
public sealed record PackItem(string Id, string Section, double Priority, string Full, string Compact, string? Group);

/// <summary>
/// Packs items into a token budget (tokens ≈ chars/4).
/// Phase 1 picks items greedily by priority with an MMR-style diversity penalty (so five snippets from one file
/// don't crowd out everything else), costing each item at its <i>compact</i> size. Phase 2 upgrades selected items
/// to their full text in priority order while budget remains. Net effect: snippets are truncated before items are dropped.
/// </summary>
public static class TokenPacker
{
    public static int Estimate(string? s) => string.IsNullOrEmpty(s) ? 0 : (s.Length + 3) / 4;

    public sealed record Packed(PackItem Item, bool UsedFull)
    {
        public string Text => UsedFull ? Item.Full : Item.Compact;
    }

    public static IReadOnlyList<Packed> Pack(IEnumerable<PackItem> items, int budgetTokens)
    {
        var pool = items.ToList();
        var selected = new List<PackItem>();
        var groupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var used = 0;
        while (pool.Count > 0)
        {
            PackItem? best = null;
            var bestScore = double.MinValue;
            foreach (var it in pool)
            {
                var n = it.Group is null ? 0 : groupCounts.GetValueOrDefault(it.Group);
                var s = it.Priority * RankingMath.DiversityPenalty(n);
                if (s > bestScore) { bestScore = s; best = it; }
            }
            pool.Remove(best!);
            var cost = Estimate(best!.Compact);
            if (used + cost > budgetTokens) continue; // try smaller remaining items
            used += cost;
            selected.Add(best);
            if (best.Group is not null) groupCounts[best.Group] = groupCounts.GetValueOrDefault(best.Group) + 1;
        }

        var full = new HashSet<string>(StringComparer.Ordinal);
        foreach (var it in selected.OrderByDescending(i => i.Priority))
        {
            var extra = Estimate(it.Full) - Estimate(it.Compact);
            if (extra <= 0) { full.Add(it.Id); continue; }
            if (used + extra > budgetTokens) continue;
            used += extra;
            full.Add(it.Id);
        }
        return selected.Select(i => new Packed(i, full.Contains(i.Id))).ToList();
    }
}
