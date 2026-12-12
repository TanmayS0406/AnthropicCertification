using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace AnthropicCertification.API.ArchitectFoundation;

public sealed class RagChunk
{
    public int Id { get; set; }
    public string Source { get; set; } = "";
    public string Text { get; set; } = "";
    public byte[] Embedding { get; set; } = [];
}

public sealed class RagDbContext(DbContextOptions<RagDbContext> options) : DbContext(options)
{
    public DbSet<RagChunk> Chunks => Set<RagChunk>();
}

public sealed record Hit(RagChunk Chunk, double Score);

/// <summary>
/// RAG building blocks over an EF Core (SQLite) table: chunking strategies, a vector index and a BM25 index.
/// Claude has no embeddings API, so <see cref="Embed"/> is a deterministic hashed bag-of-words stand-in that keeps the
/// real mechanics (vectors, cosine search). Swap it for a real embedding model and the table for SQL Server 2025's
/// VECTOR type or a vector DB in production.
/// </summary>
public sealed partial class RagStore(RagDbContext db)
{
    private const int Dimensions = 256;
    private static readonly HashSet<string> Stop = ["the", "a", "an", "of", "to", "and", "or", "is", "are", "for", "in", "on", "my", "i", "how", "much", "can", "do", "what", "with"];

    public const string Corpus = """
        ## Remote work
        Employees may work remotely up to three days per week with manager approval. Core hours are 10:00 to 15:00 in the employee's time zone. Remote workers must be reachable on chat during core hours.
        ## Expenses
        Home office setups are reimbursed up to 500 USD once every two years, including a standing desk or chair. Receipts must be submitted within 30 days through the expense portal. Meals during travel are capped at 60 USD per day.
        ## Travel
        Book flights at least 14 days ahead in economy class. Hotels must be booked through the corporate portal, with a nightly cap of 220 USD. International trips need director approval.
        ## Security
        Use the company VPN on public networks. Passwords must be at least 14 characters and rotated every 180 days. Report lost laptops or phones to the security desk within one hour.
        ## Leave
        Full-time employees receive 25 days of paid annual leave plus public holidays. Unused leave up to five days carries over to the next year. Parental leave is 16 weeks at full pay.
        ## Equipment
        Laptops are refreshed every three years. Monitors and headsets can be ordered from the equipment catalogue and are owned by the company. Return all equipment within 14 days after leaving the company.
        """;

    // ---- chunking strategies (no database needed) ----

    public static List<string> BySections(string text) =>
        text.Split("## ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => "## " + s).ToList();

    public static List<string> BySize(string text, int size = 300, int overlap = 60)
    {
        var chunks = new List<string>();
        for (var start = 0; start < text.Length; start += size - overlap) chunks.Add(text.Substring(start, Math.Min(size, text.Length - start)).Trim());
        return chunks;
    }

    public static List<string> BySentences(string text, int perChunk = 3) =>
        SentenceSplit().Split(text.Replace("## ", "")).Where(s => s.Length > 0).Chunk(perChunk).Select(c => string.Join(' ', c)).ToList();

    // ---- embeddings ----

    public static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (var token in Tokens(text))
        {
            var hash = 2166136261u;
            foreach (var ch in token) hash = (hash ^ ch) * 16777619u;
            vector[hash % Dimensions] += (hash >> 16 & 1) == 0 ? 1 : -1;
        }

        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        return norm == 0 ? vector : [.. vector.Select(v => v / norm)];
    }

    public static double Cosine(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum(); // vectors are unit length

    // ---- store ----

    public async Task SeedAsync()
    {
        await db.Database.EnsureCreatedAsync();
        if (await db.Chunks.AnyAsync()) return;

        db.Chunks.AddRange(BySections(Corpus).Select(c => new RagChunk
        {
            Source = c.Split('\n')[0].TrimStart('#', ' '),
            Text = c,
            Embedding = MemoryMarshal.AsBytes(Embed(c).AsSpan()).ToArray(),
        }));
        await db.SaveChangesAsync();
    }

    public async Task<List<Hit>> VectorSearchAsync(string query, int k)
    {
        await SeedAsync();
        var q = Embed(query);
        return (await db.Chunks.AsNoTracking().ToListAsync())
            .Select(c => new Hit(c, Cosine(q, MemoryMarshal.Cast<byte, float>(c.Embedding).ToArray())))
            .OrderByDescending(h => h.Score).Take(k).ToList();
    }

    public async Task<List<Hit>> Bm25SearchAsync(string query, int k)
    {
        await SeedAsync();
        var chunks = await db.Chunks.AsNoTracking().ToListAsync();
        var docs = chunks.Select(c => Tokens(c.Text).ToList()).ToList();
        var avg = docs.Average(d => d.Count);
        const double k1 = 1.5, b = 0.75;

        double Score(List<string> doc) => Tokens(query).Distinct().Sum(term =>
        {
            var df = docs.Count(d => d.Contains(term));
            if (df == 0) return 0;
            var idf = Math.Log(1 + (docs.Count - df + 0.5) / (df + 0.5));
            var tf = doc.Count(t => t == term);
            return idf * tf * (k1 + 1) / (tf + k1 * (1 - b + b * doc.Count / avg));
        });

        return chunks.Select((c, i) => new Hit(c, Score(docs[i]))).OrderByDescending(h => h.Score).Take(k).ToList();
    }

    /// <summary>Reciprocal rank fusion of several ranked lists.</summary>
    public static List<Hit> Fuse(int k, params List<Hit>[] rankings) =>
        rankings.SelectMany(r => r.Select((h, rank) => (h.Chunk, Rrf: 1.0 / (60 + rank + 1))))
            .GroupBy(x => x.Chunk.Id).Select(g => new Hit(g.First().Chunk, g.Sum(x => x.Rrf)))
            .OrderByDescending(h => h.Score).Take(k).ToList();

    private static IEnumerable<string> Tokens(string text) =>
        WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value.TrimEnd('s')).Where(t => t.Length > 1 && !Stop.Contains(t));

    [GeneratedRegex(@"[a-z0-9]+")] private static partial Regex WordPattern();
    [GeneratedRegex(@"(?<=[.!?])\s+")] private static partial Regex SentenceSplit();
}
