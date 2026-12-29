namespace TaiNgheVN.Core.Models;

/// <summary>
/// Cấu hình trợ lý AI Agentic RAG (bind từ appsettings.json mục "AiAssistant" hoặc biến môi trường AiAssistant__*).
/// Mặc định chạy offline (UseFakeLlm=true, Ollama/Qdrant localhost) để dev/test không cần secret thật.
/// </summary>
public class AiAssistantOptions
{
    public const string SectionName = "AiAssistant";

    public string OllamaBaseUrl { get; set; } = "http://localhost:11434";
    public string EmbeddingModel { get; set; } = "bge-m3";
    public int EmbeddingDimensions { get; set; } = 1024;
    public string QdrantBaseUrl { get; set; } = "http://localhost:6333";
    public string QdrantCollection { get; set; } = "tainghevn_knowledge";
    public string QdrantApiKey { get; set; } = string.Empty;
    public string DeepSeekBaseUrl { get; set; } = "https://api.deepseek.com";
    public string DeepSeekModel { get; set; } = "deepseek-chat";
    public string DeepSeekApiKey { get; set; } = string.Empty;
    public bool UseFakeLlm { get; set; } = true;
    public int QueryEmbeddingTimeoutSeconds { get; set; } = 30;
    public int BatchEmbeddingTimeoutSeconds { get; set; } = 120;
    public int LlmTimeoutSeconds { get; set; } = 60;
    public double SimilarityThreshold { get; set; } = 0.45;
    public int InitialTopK { get; set; } = 8;
    public int ExpandedTopK { get; set; } = 24;
    public bool EnableBackgroundWorker { get; set; } = true;
    public int WorkerPollIntervalSeconds { get; set; } = 5;
    public int WorkerLeaseSeconds { get; set; } = 300;
    public int MaxRetryBackoffSeconds { get; set; } = 300;
    public int MaxRetryCount { get; set; } = 5;
    public bool EnableWidget { get; set; } = false;

    public string EffectiveEmbeddingModel => string.IsNullOrWhiteSpace(EmbeddingModel) ? "bge-m3" : EmbeddingModel.Trim();
    public int EffectiveEmbeddingDimensions => EmbeddingDimensions > 0 ? EmbeddingDimensions : 1024;
    public string EffectiveQdrantCollection => string.IsNullOrWhiteSpace(QdrantCollection) ? "tainghevn_knowledge" : QdrantCollection.Trim();
    public string EffectiveDeepSeekModel => string.IsNullOrWhiteSpace(DeepSeekModel) ? "deepseek-chat" : DeepSeekModel.Trim();

    public TimeSpan QueryEmbeddingTimeout => TimeSpan.FromSeconds(QueryEmbeddingTimeoutSeconds > 0 ? QueryEmbeddingTimeoutSeconds : 30);
    public TimeSpan BatchEmbeddingTimeout => TimeSpan.FromSeconds(BatchEmbeddingTimeoutSeconds > 0 ? BatchEmbeddingTimeoutSeconds : 120);
    public TimeSpan LlmTimeout => TimeSpan.FromSeconds(LlmTimeoutSeconds > 0 ? LlmTimeoutSeconds : 60);

    public double EffectiveSimilarityThreshold => double.IsFinite(SimilarityThreshold) ? SimilarityThreshold : 0.45;
    public int EffectiveInitialTopK => InitialTopK > 0 ? InitialTopK : 8;
    public int EffectiveExpandedTopK => ExpandedTopK > 0 ? ExpandedTopK : 24;
    public int EffectiveWorkerPollIntervalSeconds => WorkerPollIntervalSeconds > 0 ? WorkerPollIntervalSeconds : 5;
    public int EffectiveWorkerLeaseSeconds => WorkerLeaseSeconds > 0 ? WorkerLeaseSeconds : 300;
    public int EffectiveMaxRetryBackoffSeconds => MaxRetryBackoffSeconds > 0 ? MaxRetryBackoffSeconds : 300;
    public int EffectiveMaxRetryCount => MaxRetryCount > 0 ? MaxRetryCount : 5;
}
