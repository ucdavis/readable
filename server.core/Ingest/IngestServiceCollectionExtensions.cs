using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using server.core.Remediate;
using server.core.Remediate.AltText;
using server.core.Remediate.Bookmarks;
using server.core.Remediate.Rasterize;
using server.core.Remediate.Table;
using server.core.Remediate.Title;

namespace server.core.Ingest;

public static class IngestServiceCollectionExtensions
{
    internal const string DefaultRemediationModel = "gpt-6-luna";

    /// <summary>
    /// Registers the PDF ingest pipeline (blob read, PDF processing, autotagging, and remediation).
    /// </summary>
    /// <remarks>
    /// When PDF remediation is enabled, OpenAI-backed services are required for title and alt text generation.
    /// Model selection can be overridden via <c>OPENAI_ALT_TEXT_MODEL</c>, <c>OPENAI_PDF_TITLE_MODEL</c>,
    /// <c>OPENAI_PDF_TABLE_CLASSIFICATION_MODEL</c>, and <c>OPENAI_PDF_CHARACTER_ENCODING_MODEL</c>.
    /// When Adobe PDF Services is enabled, credentials must be provided via environment variables
    /// or configuration settings.
    /// </remarks>
    public static IServiceCollection AddFileIngest(this IServiceCollection services, Action<FileIngestOptions>? configure = null)
    {
        var options = new FileIngestOptions();
        configure?.Invoke(options);

        services.AddOptions<PdfProcessorOptions>().Configure(o =>
        {
            o.UseAdobePdfServices = options.UseAdobePdfServices;
            o.UsePdfRemediationProcessor = options.UsePdfRemediationProcessor;
            o.UsePdfBookmarks = options.UsePdfBookmarks;
            o.AutotagTaggedPdfs = options.AutotagTaggedPdfs;
            o.MaxPagesPerChunk = options.PdfMaxPagesPerChunk;
            o.MaxUploadPages = options.MaxUploadPages;
            o.WorkDirRoot = options.PdfWorkDirRoot;
        });
        services.AddSingleton<IBlobStreamOpener, AzureBlobStreamOpener>();
        services.AddSingleton<IBlobStorage, AzureBlobStorage>();
        services.AddSingleton(sp => IngestQueueOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<IIngestQueueClient>(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var serviceBusConnection =
                configuration["ServiceBus"]
                ?? configuration["ServiceBus:ConnectionString"]
                ?? configuration["ServiceBus__ConnectionString"];

            if (string.IsNullOrWhiteSpace(serviceBusConnection))
            {
                var configuredAutotagProvider =
                    configuration["Ingest:AutotagProvider"]
                    ?? configuration["INGEST_AUTOTAG_PROVIDER"]
                    ?? options.AutotagProvider;

                if (options.UseAdobePdfServices && IsOpenDataLoaderAutotagProvider(configuredAutotagProvider))
                {
                    throw new InvalidOperationException(
                        "OpenDataLoader queued ingest requires ServiceBus, ServiceBus:ConnectionString, or ServiceBus__ConnectionString.");
                }

                return new DisabledIngestQueueClient();
            }

            var client = new ServiceBusClient(serviceBusConnection);
            return new AzureIngestQueueClient(client, sp.GetRequiredService<IngestQueueOptions>());
        });

        if (options.UseAdobePdfServices)
        {
            services.AddSingleton<IAdobePdfServicesRateLimiter, SqlAdobePdfServicesRateLimiter>();
            services.AddSingleton<IAdobePdfServices>(sp =>
            {
                var configuration = sp.GetRequiredService<IConfiguration>();
                EnsureAdobeCredentialsConfigured(configuration);
                return new AdobePdfServices(
                    configuration,
                    sp.GetRequiredService<ILogger<AdobePdfServices>>(),
                    sp.GetRequiredService<IAdobePdfServicesRateLimiter>());
            });
        }
        else
        {
            services.AddSingleton<IAdobePdfServicesRateLimiter, NoopAdobePdfServicesRateLimiter>();
            services.AddSingleton<IAdobePdfServices, NoopAdobePdfServices>();
        }
        services.AddSingleton<IAutotagProvider>(sp => sp.GetRequiredService<IAdobePdfServices>());
        services.AddSingleton<IAccessibilityChecker>(sp => sp.GetRequiredService<IAdobePdfServices>());

        if (options.UsePdfRemediationProcessor)
        {
            services.AddOptions<PdfRemediationOptions>().Configure<IConfiguration>((o, configuration) =>
            {
                o.ClassifyImagesOutsideFigures = configuration.GetValue<bool?>("Ingest:ClassifyImagesOutsideFigures")
                    ?? configuration.GetValue<bool?>("INGEST_CLASSIFY_IMAGES_OUTSIDE_FIGURES") ?? true;
                o.ImageClassificationTimeoutSeconds = configuration.GetValue<int?>("Ingest:ImageClassificationTimeoutSeconds")
                    ?? configuration.GetValue<int?>("INGEST_IMAGE_CLASSIFICATION_TIMEOUT_SECONDS") ?? 30;
                o.ImageMeaningfulConfidenceThreshold = configuration.GetValue<double?>("Ingest:ImageMeaningfulConfidenceThreshold")
                    ?? configuration.GetValue<double?>("INGEST_IMAGE_MEANINGFUL_CONFIDENCE_THRESHOLD") ?? 0.80;
                o.GenerateLinkAltText =
                    configuration.GetValue<bool>("Ingest:GenerateLinkAltText")
                    || configuration.GetValue<bool>("INGEST_GENERATE_LINK_ALT_TEXT");

                o.DemoteSmallTablesWithoutHeaders =
                    configuration.GetValue<bool?>("Ingest:DemoteSmallTablesWithoutHeaders")
                    ?? configuration.GetValue<bool?>("INGEST_DEMOTE_SMALL_TABLES_WITHOUT_HEADERS")
                    ?? true;

                o.PromoteFirstRowHeadersForNoHeaderTables =
                    configuration.GetValue<bool?>("Ingest:PromoteFirstRowHeadersForNoHeaderTables")
                    ?? configuration.GetValue<bool?>("INGEST_PROMOTE_FIRST_ROW_HEADERS_FOR_NO_HEADER_TABLES")
                    ?? true;

                o.DemoteLikelyFormLayoutTables =
                    configuration.GetValue<bool?>("Ingest:DemoteLikelyFormLayoutTables")
                    ?? configuration.GetValue<bool?>("INGEST_DEMOTE_LIKELY_FORM_LAYOUT_TABLES")
                    ?? true;

                o.DemoteNoHeaderTables =
                    configuration.GetValue<bool?>("Ingest:DemoteNoHeaderTables")
                    ?? configuration.GetValue<bool?>("INGEST_DEMOTE_NO_HEADER_TABLES")
                    ?? configuration.GetValue<bool?>("Ingest:DemoteLikelyFormLayoutTables")
                    ?? configuration.GetValue<bool?>("INGEST_DEMOTE_LIKELY_FORM_LAYOUT_TABLES")
                    ?? true;

                o.NoHeaderTableClassificationTimeoutSeconds =
                    configuration.GetValue<int?>("Ingest:NoHeaderTableClassificationTimeoutSeconds")
                    ?? configuration.GetValue<int?>("INGEST_NO_HEADER_TABLE_CLASSIFICATION_TIMEOUT_SECONDS")
                    ?? 30;

                o.UseAiCharacterEncodingRepair =
                    configuration.GetValue<bool?>("Ingest:UseAiCharacterEncodingRepair")
                    ?? configuration.GetValue<bool?>("INGEST_USE_AI_CHARACTER_ENCODING_REPAIR")
                    ?? true;

                o.CharacterEncodingRepairConfidenceThreshold =
                    configuration.GetValue<double?>("Ingest:CharacterEncodingRepairConfidenceThreshold")
                    ?? configuration.GetValue<double?>("INGEST_CHARACTER_ENCODING_REPAIR_CONFIDENCE_THRESHOLD")
                    ?? 0.50;

                o.OpenAiMaxConcurrency = Math.Clamp(
                    configuration.GetValue<int?>("Ingest:OpenAiMaxConcurrency")
                    ?? configuration.GetValue<int?>("INGEST_OPENAI_MAX_CONCURRENCY")
                    ?? 4,
                    1,
                    8);
            });

            services.AddSingleton<OpenAiRemediationConfig>(sp =>
            {
                var configuration = sp.GetRequiredService<IConfiguration>();
                var apiKey = GetOpenAiApiKey(configuration);
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    throw new InvalidOperationException(
                        "PDF remediation is enabled but no OpenAI API key is configured. Set OPENAI_API_KEY.");
                }

                var altTextModel =
                    configuration["OPENAI_ALT_TEXT_MODEL"]
                    ?? configuration["OpenAI:AltTextModel"]
                    ?? configuration["OpenAI__AltTextModel"]
                    ?? DefaultRemediationModel;

                var pdfTitleModel =
                    configuration["OPENAI_PDF_TITLE_MODEL"]
                    ?? configuration["OpenAI:PdfTitleModel"]
                    ?? configuration["OpenAI__PdfTitleModel"]
                    ?? DefaultRemediationModel;

                var pdfTableClassificationModel =
                    configuration["OPENAI_PDF_TABLE_CLASSIFICATION_MODEL"]
                    ?? configuration["OpenAI:PdfTableClassificationModel"]
                    ?? configuration["OpenAI__PdfTableClassificationModel"]
                    ?? DefaultRemediationModel;

                var pdfCharacterEncodingModel =
                    configuration["OPENAI_PDF_CHARACTER_ENCODING_MODEL"]
                    ?? configuration["OpenAI:PdfCharacterEncodingModel"]
                    ?? configuration["OpenAI__PdfCharacterEncodingModel"]
                    ?? DefaultRemediationModel;

                return new OpenAiRemediationConfig(
                    apiKey,
                    GetOpenAiEndpoint(configuration),
                    altTextModel,
                    pdfTitleModel,
                    pdfTableClassificationModel,
                    pdfCharacterEncodingModel);
            });
            services.AddSingleton<IAltTextService>(sp =>
            {
                var cfg = sp.GetRequiredService<OpenAiRemediationConfig>();
                return new OpenAIAltTextService(cfg.ApiKey, cfg.AltTextModel, cfg.Endpoint);
            });
            services.AddSingleton<IPdfTitleService>(sp =>
            {
                var cfg = sp.GetRequiredService<OpenAiRemediationConfig>();
                return new OpenAIPdfTitleService(cfg.ApiKey, cfg.PdfTitleModel, cfg.Endpoint);
            });
            services.AddSingleton<IPdfTableClassificationService>(sp =>
            {
                var cfg = sp.GetRequiredService<OpenAiRemediationConfig>();
                return new OpenAIPdfTableClassificationService(cfg.ApiKey, cfg.PdfTableClassificationModel, cfg.Endpoint);
            });
            services.AddSingleton<IPdfCharacterEncodingRepairService>(sp =>
            {
                var cfg = sp.GetRequiredService<OpenAiRemediationConfig>();
                return new OpenAIPdfCharacterEncodingRepairService(cfg.ApiKey, cfg.PdfCharacterEncodingModel, cfg.Endpoint);
            });
            if (options.UsePdfBookmarks)
            {
                services.AddSingleton<IPdfBookmarkService, PdfBookmarkService>();
            }
            else
            {
                services.AddSingleton<IPdfBookmarkService, NoopPdfBookmarkService>();
            }

            services.AddSingleton<IPdfPageRasterizer, DocnetPdfPageRasterizer>();
            services.AddSingleton<IPdfRemediationProcessor, PdfRemediationProcessor>();
        }
        else
        {
            services.AddSingleton<IPdfRemediationProcessor, NoopPdfRemediationProcessor>();
        }

        services.AddSingleton<PdfProcessor>();
        services.AddSingleton<IPdfProcessor>(sp => sp.GetRequiredService<PdfProcessor>());
        services.AddSingleton<IPdfPipelineProcessor>(sp => sp.GetRequiredService<PdfProcessor>());
        services.AddSingleton<IFileIngestProcessor, FileIngestProcessor>();
        return services;
    }

    private static void EnsureAdobeCredentialsConfigured(IConfiguration configuration)
    {
        AdobePdfServices.EnsureCredentialsConfigured(configuration);
    }

    private static bool IsOpenDataLoaderAutotagProvider(string? value)
    {
        return string.Equals(
            value,
            FileIngestOptions.AutotagProviders.OpenDataLoader,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetOpenAiApiKey(IConfiguration configuration)
    {
        return
            configuration["OPENAI_API_KEY"]
            ?? configuration["OpenAI:ApiKey"]
            ?? configuration["OpenAI__ApiKey"];
    }

    private static string? GetOpenAiEndpoint(IConfiguration configuration)
    {
        return
            configuration["OPENAI_ENDPOINT"]
            ?? configuration["OPENAI_BASE_URL"]
            ?? configuration["OpenAI:Endpoint"]
            ?? configuration["OpenAI:BaseUrl"]
            ?? configuration["OpenAI__Endpoint"]
            ?? configuration["OpenAI__BaseUrl"];
    }

    private sealed record OpenAiRemediationConfig(
        string ApiKey,
        string? Endpoint,
        string AltTextModel,
        string PdfTitleModel,
        string PdfTableClassificationModel,
        string PdfCharacterEncodingModel);
}
