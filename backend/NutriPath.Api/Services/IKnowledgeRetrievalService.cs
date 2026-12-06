using NutriPath.Api.Models;

namespace NutriPath.Api.Services;

public interface IKnowledgeRetrievalService
{
    Task EnsureIndexBuiltAsync();
    List<KnowledgeChunk> Search(string query, int topK);
    Task<List<KnowledgeChunk>> SearchAsync(string query) => Task.FromResult(Search(query, 3));

    /// <summary>
    /// Up to <paramref name="maxCandidates"/> relevant chunks, best first, with no character cap: the
    /// caller selects within its token budget. Only chunks that passed the retrieval thresholds
    /// (approved, matching language, similarity limits) are returned.
    /// </summary>
    Task<List<KnowledgeChunk>> SearchCandidatesAsync(string query, int maxCandidates) => SearchAsync(query);
}
