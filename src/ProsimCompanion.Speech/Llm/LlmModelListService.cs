using Microsoft.Extensions.Logging;
using ProsimCompanion.Core.Configuration;
using ProsimCompanion.Core.State;

namespace ProsimCompanion.Speech.Llm;

/// <summary>
/// The model list for the settings page (rc.20, B5): the same read as the start-up model
/// check (<see cref="OpenAiChatClient.ListModelsAsync(BriefingOptions, CancellationToken)"/>),
/// with the settings of the page and no exception for a server that does not answer.
/// It records nothing: the page's read is not a health result.
/// </summary>
public sealed class LlmModelListService : ILlmModelList
{
    private readonly OpenAiChatClient _llm;
    private readonly ILogger<LlmModelListService> _logger;

    public LlmModelListService(OpenAiChatClient llm, ILogger<LlmModelListService> logger)
    {
        ArgumentNullException.ThrowIfNull(llm);
        ArgumentNullException.ThrowIfNull(logger);
        _llm = llm;
        _logger = logger;
    }

    public async Task<LlmModelListing> ListAsync(BriefingOptions settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            var models = await _llm.ListModelsAsync(settings, cancellationToken).ConfigureAwait(false);
            return new LlmModelListing(models, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // An address that is no address, a server that is off, a 404 for a server with
            // no list address, the 10 s limit: all are "no list", and the page says why.
            _logger.LogDebug(ex, "LLM model list for the settings page: no list");
            return new LlmModelListing([], ex.Message);
        }
    }
}
