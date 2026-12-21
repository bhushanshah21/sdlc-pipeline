using System.Text;

namespace Factory.Orchestrator.Memory;

/// <summary>
/// Deterministic, offline embedder (feature hashing): word unigrams, word bigrams and character trigrams are
/// hashed with FNV-1a into a fixed number of signed buckets and L2-normalised. Same text, same vector, on every
/// machine. Good enough to find near-duplicate backlog items and recurring lessons in a pilot; switch
/// Factory:Memory:Embedding:Provider to OpenAI, Voyage or Ollama for semantic similarity.
/// </summary>
public sealed class LocalHashingEmbeddingService : IEmbeddingService
{
    public const int DefaultDimensions = 384;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "has", "in", "is", "it", "its", "of", "on",
        "or", "so", "that", "the", "this", "to", "was", "were", "will", "with", "we", "our", "you", "your",
    };

    public LocalHashingEmbeddingService(int dimensions = DefaultDimensions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dimensions, 16);
        Dimensions = dimensions;
    }

    public int Dimensions { get; }

    public string ModelId => $"local-hash-{Dimensions}";

    public Task<float[]> EmbedAsync(string text, EmbeddingPurpose purpose, CancellationToken cancellationToken) =>
        Task.FromResult(Embed(text));

    public float[] Embed(string? text)
    {
        var vector = new double[Dimensions];
        var tokens = Tokenize(text ?? "");
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            Add(vector, "w:" + token, 1.0);
            if (i > 0)
            {
                Add(vector, "b:" + tokens[i - 1] + " " + token, 0.7);
            }

            if (token.Length >= 4)
            {
                var padded = "^" + token + "$";
                for (var c = 0; c + 3 <= padded.Length; c++)
                {
                    Add(vector, "c:" + padded.Substring(c, 3), 0.25);
                }
            }
        }

        var norm = Math.Sqrt(vector.Sum(v => v * v));
        var result = new float[Dimensions];
        if (norm < 1e-12)
        {
            result[0] = 1f; // Empty text: a fixed unit vector (cosine with a zero vector is undefined).
            return result;
        }

        for (var i = 0; i < Dimensions; i++)
        {
            result[i] = (float)(vector[i] / norm);
        }

        return result;
    }

    internal static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var ch in text.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return tokens;

        void Flush()
        {
            if (current.Length >= 2)
            {
                var token = current.ToString();
                if (!StopWords.Contains(token))
                {
                    tokens.Add(token);
                }
            }

            current.Clear();
        }
    }

    private void Add(double[] vector, string feature, double weight)
    {
        var hash = Fnv1a64(feature);
        var index = (int)(hash % (ulong)Dimensions);
        vector[index] += (hash >> 63) == 0 ? weight : -weight;
    }

    private static ulong Fnv1a64(string value)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offset;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            hash ^= b;
            hash *= prime;
        }

        return hash;
    }
}
