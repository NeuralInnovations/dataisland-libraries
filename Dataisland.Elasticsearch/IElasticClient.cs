namespace Dataisland.Elasticsearch;

public interface IElasticClient
{
    // Connectivity
    Task<bool> PingAsync(CancellationToken ct = default);

    // Lifecycle
    Task EnsureIlmPolicyAsync(CancellationToken ct = default);

    // Index management
    Task<bool> CreateIndexAsync(string indexName, Action<IndexMappingBuilder> configureMappings, CancellationToken ct = default);
    Task<bool> DeleteIndexAsync(string indexName, CancellationToken ct = default);
    Task<bool> IndexExistsAsync(string indexName, CancellationToken ct = default);
    Task EnsureVectorIndexAsync(string indexName, CancellationToken ct = default);
    Task ReindexAsync(string sourceIndex, string targetIndex, CancellationToken ct = default);

    // Document operations
    Task IndexDocumentAsync<T>(string indexName, string docId, T document, CancellationToken ct = default);
    Task BulkIndexAsync<T>(string indexName, IEnumerable<(string Id, T Document)> documents, CancellationToken ct = default);
    Task<int> CopyByFileIdAsync(string sourceIndex, string targetIndex, string fileId, CancellationToken ct = default);
    Task<long> UpdateFileTypeByFileIdsAsync(string indexName, IReadOnlyCollection<string> fileIds, int fileType, CancellationToken ct = default);

    /// <summary>
    /// Sets the type of every chunk of one file: <c>file_type</c> to <paramref name="fileType"/>, and
    /// <c>file_types</c> to <paramref name="fileTypes"/> when the file has more than one type, removed
    /// otherwise. Returns the number of chunks updated.
    /// </summary>
    Task<long> UpdateFileTypesByFileIdAsync(string indexName, string fileId, int fileType,
        IReadOnlyCollection<int>? fileTypes, CancellationToken ct = default);

    /// <summary>
    /// Writes regenerated metadata (ICD codes, summary, metadata blob, document date) into every
    /// chunk of one file. Null arguments are left untouched. No re-parse or re-embed is needed:
    /// the chunk vector comes from `text`, which metadata regeneration does not change.
    /// </summary>
    Task<long> UpdateFileMetadataByFileIdAsync(
        string indexName,
        string fileId,
        IReadOnlyCollection<string>? icd10Codes,
        string? summary,
        string? metadata,
        string? documentDate,
        CancellationToken ct = default);
    Task DeleteDocumentAsync(string indexName, string docId, CancellationToken ct = default);
    Task DeleteByFileIdAsync(string indexName, string fileId, CancellationToken ct = default);

    // Search
    Task<IReadOnlyList<SearchHit<T>>> KnnSearchAsync<T>(
        string[] indices, float[] queryVector, int k, string? fileIdFilter = null, int[]? fileTypeFilters = null, CancellationToken ct = default);

    Task<IReadOnlyList<SearchHit<T>>> MultiSearchAsync<T>(
        string[] indices, float[][] queryVectors, int k, string? fileIdFilter = null, int[]? fileTypeFilters = null, CancellationToken ct = default);

    Task<IReadOnlyList<SearchHit<T>>> SearchByMetadataAsync<T>(
        string[] indices, string[] queries, int[]? fileTypeFilters = null, CancellationToken ct = default);

    Task<IReadOnlyList<SearchHit<T>>> SearchByTermAsync<T>(
        string[] indices, string field, string value, int size = 100, CancellationToken ct = default);

    Task<IReadOnlyList<SearchHit<T>>> SearchByTextAsync<T>(
        string[] indices, string query, int size = 10000, CancellationToken ct = default);

    Task<IReadOnlyList<SearchHit<T>>> FindEmptyMetadataAsync<T>(
        string[] indices, int size = 10000, CancellationToken ct = default);

    /// <summary>
    /// Keyword (BM25) search over the chunks of ONE file — "find the passages of this document that
    /// talk about X". Unlike <see cref="MultiSearchAsync{T}"/> it needs no query embedding, so it does
    /// not wait on the embeddings sidecar and costs milliseconds.
    /// </summary>
    Task<IReadOnlyList<SearchHit<T>>> SearchFileByKeywordsAsync<T>(
        string[] indices, string fileId, FileKeywordQuery query, int size, CancellationToken ct = default);

    /// <summary>
    /// The first chunks of ONE file in reading order (page ascending) — how the document opens. No relevance is involved:
    /// a document that never names its own scope is represented by its opening, and a keyword search cannot return the
    /// title page of a document whose title page holds none of the searched words. Callers that need the exact order
    /// inside a page break ties themselves (the chunk number is the part of the id after '#').
    /// </summary>
    Task<IReadOnlyList<SearchHit<T>>> ReadFileOpeningAsync<T>(
        string[] indices, string fileId, int size, CancellationToken ct = default);
}

public record SearchHit<T>(string Id, float Score, T Source);

/// <summary>What to look for inside one file. Any clause may match; more matches rank higher.</summary>
/// <param name="Phrases">Matched against chunk text, each with its own weight.</param>
/// <param name="Prefixes">
/// Word beginnings matched against chunk text. The index uses the standard analyzer, which has no
/// Ukrainian stemmer, so "лікування" never matches "лікуванні" — a prefix such as "лікуван" does.
/// </param>
public record FileKeywordQuery(IReadOnlyList<WeightedText> Phrases, IReadOnlyList<string> Prefixes);

public record WeightedText(string Text, float Boost = 1f);
