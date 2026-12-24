using OpenCodeNet.Core.Chat;
using OpenCodeNet.Core.Codemode;
using OpenCodeNet.Core.Config;
using OpenCodeNet.Core.Providers;

namespace OpenCodeNet.Server;

/// <summary>
/// 把服务端配置的 OpenAI 兼容模型接入 Code Mode agents 的 llm()/agent() 模型调用。
/// 未配置模型时返回明确的不可用错误，而不影响其他 Code Mode 脚本。
/// </summary>
public sealed class ServerCodeModeAgentTurnRunner(string root) : ICodeModeAgentTurnRunner
{
    public async Task<CodeModeAgentTurnResult> RunAsync(CodeModeAgentTurnRequest request, CancellationToken ct)
    {
        var config = ConfigLoader.Load(root);
        var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL");
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = config.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://api.openai.com/v1";
        var modelName = Environment.GetEnvironmentVariable("OPENCODE_MODEL");
        if (string.IsNullOrWhiteSpace(modelName)) modelName = request.Model ?? config.Model;
        var apiKeyEnv = string.IsNullOrWhiteSpace(config.ApiKeyEnv) ? "OPENAI_API_KEY" : config.ApiKeyEnv;
        var apiKey = Environment.GetEnvironmentVariable(apiKeyEnv);
        var isLocal = baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                      baseUrl.Contains("127.0.0.1", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(modelName) || (string.IsNullOrEmpty(apiKey) && !isLocal))
            throw new CodeModeAgentException("Code Mode agents require a configured model (OPENCODE_MODEL / OPENAI_API_KEY).");

        var cleanModel = modelName.Contains('#') ? modelName[..modelName.IndexOf('#')] : modelName;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(180) };
        IChatModel model = new OpenAiCompatibleModel(http, new OpenAiModelOptions
        {
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            Model = cleanModel,
            Temperature = config.Temperature,
        });
        return await new LocalCodeModeAgentTurnRunner(model).RunAsync(request, ct).ConfigureAwait(false);
    }
}
