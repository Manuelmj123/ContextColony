using System.Text;
using ContextColony.Application.AI;

namespace ContextColony.Infrastructure.AI;

/// <summary>
/// The default, zero-dependency embedding model ("builtin-hash-v1").
/// <para>
/// Why a hashing embedder? ContextColony must work fully offline with no paid APIs. A feature-hashing
/// ("hashing trick") embedding is deterministic, instantaneous and needs no model download, yet captures
/// lexical/identifier similarity well — which is exactly what code search needs most ("OrderCreatedEvent"
/// should match "order created event"). It is not a semantic model (it won't know "invoice" ≈ "bill"),
/// so retrieval combines it with full-text and identifier channels, and users can switch to Ollama/OpenAI.
/// </para>
/// Features: identifier-aware tokens (camelCase / snake_case / kebab split + original token), word unigrams,
/// bigrams, and character trigrams; sublinear tf (1+ln tf) × feature weight; signed FNV-1a hashing into
/// <c>dims</c> buckets (the sign bit reduces collision bias); L2 normalisation so cosine = dot product.
/// </summary>
public sealed class BuiltinEmbeddingProvider : IEmbeddingProvider
{
    public const int DefaultDimensions = 384;
    public string Name => AiProviderNames.Builtin;
    public bool IsLocal(AiProviderConfig config) => true;

    public Task<(IReadOnlyList<float[]> Vectors, int InputTokens)> EmbedAsync(AiProviderConfig config, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var dims = config.Dimensions is > 0 ? config.Dimensions.Value : DefaultDimensions;
        var vectors = new float[texts.Count][];
        for (var i = 0; i < texts.Count; i++) vectors[i] = HashEmbedder.Embed(texts[i], dims);
        return Task.FromResult(((IReadOnlyList<float[]>)vectors, 0));
    }
}

/// <summary>Pure implementation of the builtin feature-hashing embedding (unit tested).</summary>
public static class HashEmbedder
{
    private const double UnigramWeight = 1.0;
    private const double WholeIdentifierWeight = 0.6;
    private const double BigramWeight = 0.7;
    private const double TrigramWeight = 0.25;
    private const int MaxChars = 32_000;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "for", "is", "are", "be", "by", "with", "as", "at",
        "it", "this", "that", "from", "we", "i", "you", "how", "what", "when", "where", "do", "does", "should",
        "can", "if", "then", "else", "return", "var", "let", "const", "new", "public", "private", "static", "void",
        "using", "import", "class", "def", "func", "function", "string", "int", "true", "false", "null", "none",
    };

    public static float[] Embed(string? text, int dims)
    {
        var acc = new double[dims];
        var features = new Dictionary<string, (int Count, double Weight)>(StringComparer.Ordinal);

        void Add(string feature, double weight)
        {
            features[feature] = features.TryGetValue(feature, out var f) ? (f.Count + 1, Math.Max(f.Weight, weight)) : (1, weight);
        }

        var s = text ?? "";
        if (s.Length > MaxChars) s = s[..MaxChars];
        string? prev = null;
        foreach (var raw in RawTokens(s))
        {
            var parts = SplitIdentifier(raw);
            if (parts.Count > 1) Add("w:" + raw.ToLowerInvariant(), WholeIdentifierWeight);
            foreach (var p in parts)
            {
                var term = Stem(p);
                if (term.Length == 0) continue;
                var stop = StopWords.Contains(term);
                if (!stop) Add("u:" + term, UnigramWeight);
                if (prev is not null && !stop) Add("b:" + prev + "_" + term, BigramWeight);
                if (!stop && term.Length >= 3)
                {
                    var padded = "#" + term + "#";
                    for (var i = 0; i + 3 <= padded.Length; i++) Add("c:" + padded.Substring(i, 3), TrigramWeight);
                }
                prev = stop ? prev : term;
            }
        }

        foreach (var (feature, (count, weight)) in features)
        {
            var h = Fnv1a64(feature);
            var idx = (int)(h % (ulong)dims);
            var sign = ((h >> 40) & 1) == 0 ? 1.0 : -1.0;
            acc[idx] += sign * weight * (1.0 + Math.Log(count));
        }

        var norm = Math.Sqrt(acc.Sum(v => v * v));
        var result = new float[dims];
        if (norm < 1e-12)
        {
            result[0] = 1f; // empty text: a valid unit vector (cosine distance is undefined for zero vectors)
            return result;
        }
        for (var i = 0; i < dims; i++) result[i] = (float)(acc[i] / norm);
        return result;
    }

    public static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na <= 0 || nb <= 0 ? 0 : dot / Math.Sqrt(na * nb);
    }

    /// <summary>Raw tokens: runs of letters/digits/underscore (dots, slashes, dashes split tokens, then identifiers split further).</summary>
    internal static IEnumerable<string> RawTokens(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(ch);
            else if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>"OrderCreatedEvent" → order, created, event; "order_id" → order, id; "HTTPServer2" → http, server, 2.</summary>
    public static List<string> SplitIdentifier(string token)
    {
        var parts = new List<string>();
        foreach (var chunk in token.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            var start = 0;
            for (var i = 1; i < chunk.Length; i++)
            {
                char p = chunk[i - 1], c = chunk[i];
                var boundary =
                    (char.IsLower(p) && char.IsUpper(c)) ||
                    (char.IsLetter(p) && char.IsDigit(c)) || (char.IsDigit(p) && char.IsLetter(c)) ||
                    (char.IsUpper(p) && char.IsUpper(c) && i + 1 < chunk.Length && char.IsLower(chunk[i + 1]));
                if (boundary) { parts.Add(chunk[start..i].ToLowerInvariant()); start = i; }
            }
            parts.Add(chunk[start..].ToLowerInvariant());
        }
        return parts;
    }

    /// <summary>Very light plural stemming so "orders" ≈ "order", "entries" ≈ "entry".</summary>
    internal static string Stem(string t)
    {
        if (t.Length > 4 && t.EndsWith("ies", StringComparison.Ordinal)) return t[..^3] + "y";
        if (t.Length > 3 && t.EndsWith('s') && !t.EndsWith("ss", StringComparison.Ordinal) && !t.EndsWith("us", StringComparison.Ordinal) && !t.EndsWith("is", StringComparison.Ordinal))
            return t[..^1];
        return t;
    }

    /// <summary>Stable 64-bit FNV-1a (string.GetHashCode is randomized per process and must never be used for persisted vectors).</summary>
    public static ulong Fnv1a64(string s)
    {
        const ulong offset = 14695981039346656037UL, prime = 1099511628211UL;
        var h = offset;
        foreach (var b in Encoding.UTF8.GetBytes(s)) { h ^= b; h *= prime; }
        // final avalanche (murmur fmix64) to spread low-entropy keys across buckets
        h ^= h >> 33; h *= 0xff51afd7ed558ccdUL; h ^= h >> 33; h *= 0xc4ceb9fe1a85ec53UL; h ^= h >> 33;
        return h;
    }
}
