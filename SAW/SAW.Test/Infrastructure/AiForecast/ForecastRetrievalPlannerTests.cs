using FluentAssertions;
using SAW.Infrastructure.AiChat.Rag;
using SAW.Infrastructure.AiForecast;
using Xunit;

namespace SAW.Test.Infrastructure.AiForecast;

public sealed class ForecastRetrievalPlannerTests
{
    private static KnowledgeHit Hit(string file, int index, float score) =>
        new(KnowledgeHit.MakeChunkId(file, index), file, "Tiêu đề", index, score, $"nội dung {file} {index}");

    private sealed class FakeRetriever(Func<string, KnowledgeRetrieval> respond) : IKnowledgeRetriever
    {
        public List<string> Queries { get; } = [];
        public string? DocType { get; private set; }
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<KnowledgeRetrieval>> RetrieveManyAsync(
            IReadOnlyList<string> queries, string? docType, int topK, float minScore, CancellationToken ct = default)
        {
            CallCount++;
            DocType = docType;
            Queries.AddRange(queries);
            return Task.FromResult<IReadOnlyList<KnowledgeRetrieval>>(queries.Select(respond).ToArray());
        }

        public Task<string?> GetActiveCollectionNameAsync(CancellationToken ct = default) =>
            Task.FromResult<string?>("saw-kb-v1");
    }

    [Fact]
    public void BuildQueries_CombinesDistinctCropsWithFixedTopicsAndNeverUsesModelText()
    {
        var queries = ForecastRetrievalPlanner.BuildQueries(["Xoài", "xoài", "Gạo ST25", "N/A", " "]);

        queries.Count(q => q.Crop == "Xoài").Should().Be(ForecastRetrievalPlanner.CropTopics.Length);
        queries.Count(q => q.Crop == "Gạo ST25").Should().Be(ForecastRetrievalPlanner.CropTopics.Length);
        queries.Count(q => q.Crop is null).Should().Be(ForecastRetrievalPlanner.GeneralTopics.Length);
        queries.Should().OnlyContain(q => q.Crop == null || q.Query.StartsWith(q.Crop + ": "));
        queries.Select(q => q.Query).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void BuildQueries_IsDeterministicRegardlessOfCropOrder()
    {
        ForecastRetrievalPlanner.BuildQueries(["Xoài", "Gạo ST25"]).Should()
            .Equal(ForecastRetrievalPlanner.BuildQueries(["Gạo ST25", "Xoài"]));
    }

    [Fact]
    public async Task Retrieve_SearchesOnlyKnowledgeDocsAndDeduplicatesChunksAcrossQueries()
    {
        var shared = Hit("knowledge/postharvest-causes.md", 1, 0.6f);
        var retriever = new FakeRetriever(q => new KnowledgeRetrieval(KnowledgeRetrievalStatus.Ok,
            [shared, Hit("knowledge/postharvest-roots-tubers.md", q.Length % 3, 0.5f)]));
        var planner = new ForecastRetrievalPlanner(retriever, new SpoilageRagOptions());

        var result = await planner.RetrieveAsync(["Khoai tây Đà Lạt", "Khoai tây Đà Lạt"], default);

        retriever.DocType.Should().Be("knowledge");
        retriever.CallCount.Should().Be(1);
        result.Status.Should().Be(KnowledgeRetrievalStatus.Ok);
        result.CollectionName.Should().Be("saw-kb-v1");
        var chunks = result.ChunksFor(["Khoai tây Đà Lạt"], 24);
        chunks.Select(c => c.ChunkId).Should().OnlyHaveUniqueItems().And.Contain(shared.ChunkId);
        result.Queries.Should().HaveCount(retriever.Queries.Count);
    }

    [Fact]
    public async Task ChunksFor_KeepsBestScoresWithinLimitAndOrdersBySource()
    {
        var retriever = new FakeRetriever(_ => new KnowledgeRetrieval(KnowledgeRetrievalStatus.Ok,
            [Hit("knowledge/b.md", 0, 0.9f), Hit("knowledge/a.md", 2, 0.8f), Hit("knowledge/a.md", 1, 0.3f)]));
        var result = await new ForecastRetrievalPlanner(retriever, new SpoilageRagOptions()).RetrieveAsync(["Xoài"], default);

        var chunks = result.ChunksFor(["Xoài"], 2);

        chunks.Select(c => c.ChunkId).Should().Equal("knowledge/a.md#2", "knowledge/b.md#0");
        result.ChunksFor(["Cây khác không truy hồi"], 24).Select(c => c.ChunkId)
            .Should().BeEquivalentTo("knowledge/b.md#0", "knowledge/a.md#2", "knowledge/a.md#1");
    }

    [Fact]
    public async Task Retrieve_NoHitsAboveThreshold_ReportsNoRelevantDocs()
    {
        var retriever = new FakeRetriever(_ => new KnowledgeRetrieval(KnowledgeRetrievalStatus.NoRelevantDocs, []));
        var result = await new ForecastRetrievalPlanner(retriever, new SpoilageRagOptions()).RetrieveAsync(["Xoài"], default);

        result.Status.Should().Be(KnowledgeRetrievalStatus.NoRelevantDocs);
        result.ChunksFor(["Xoài"], 24).Should().BeEmpty();
    }

    [Fact]
    public async Task Retrieve_StoreUnavailable_ReportsUnavailableWithoutThrowing()
    {
        var retriever = new FakeRetriever(_ => KnowledgeRetrieval.Unavailable);
        var result = await new ForecastRetrievalPlanner(retriever, new SpoilageRagOptions()).RetrieveAsync(["Xoài"], default);

        result.Status.Should().Be(KnowledgeRetrievalStatus.Unavailable);
        result.ChunksFor(["Xoài"], 24).Should().BeEmpty();
    }

    [Fact]
    public async Task Retrieve_SeparatesSawWorkflowDocsFromCitableCropDocs()
    {
        var sawHit = Hit("knowledge/saw-system-workflows.md", 2, 0.7f);
        var cropHit = Hit("knowledge/postharvest-roots-tubers.md", 0, 0.6f);
        var retriever = new FakeRetriever(_ => new KnowledgeRetrieval(KnowledgeRetrievalStatus.Ok, [sawHit, cropHit]));
        var planner = new ForecastRetrievalPlanner(retriever, new SpoilageRagOptions());

        var result = await planner.RetrieveAsync(["Khoai tây Đà Lạt"], default);

        retriever.Queries.Should().Contain(ForecastRetrievalPlanner.SystemTopics);
        result.ChunksFor(["Khoai tây Đà Lạt"], 24).Select(c => c.ChunkId).Should().Equal(cropHit.ChunkId);
        result.SystemChunks(8).Select(c => c.ChunkId).Should().Equal(sawHit.ChunkId);
        result.Queries.Select(q => q.Query).Should().Contain(ForecastRetrievalPlanner.SystemTopics);
    }

    [Fact]
    public async Task Retrieve_OnlySawDocsFound_StillReportsNoRelevantCropDocs()
    {
        var retriever = new FakeRetriever(_ => new KnowledgeRetrieval(KnowledgeRetrievalStatus.Ok,
            [Hit("knowledge/saw-system-workflows.md", 1, 0.7f)]));
        var result = await new ForecastRetrievalPlanner(retriever, new SpoilageRagOptions()).RetrieveAsync(["Xoài"], default);

        result.Status.Should().Be(KnowledgeRetrievalStatus.NoRelevantDocs);
        result.ChunksFor(["Xoài"], 24).Should().BeEmpty();
        result.SystemChunks(8).Should().NotBeEmpty();
        result.SystemChunks(1).Should().ContainSingle();
    }
}
