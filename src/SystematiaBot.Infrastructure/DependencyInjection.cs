using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SystematiaBot.Core.Abstractions;
using SystematiaBot.Core.Jobs;
using SystematiaBot.Infrastructure.Cv;
using SystematiaBot.Infrastructure.DjinniMcp;
using SystematiaBot.Infrastructure.Gmail;
using SystematiaBot.Infrastructure.Jobs;
using SystematiaBot.Infrastructure.Llm;
using SystematiaBot.Infrastructure.Persistence;
using SystematiaBot.Infrastructure.Persistence.Repositories;

namespace SystematiaBot.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddPersistence(this IServiceCollection services, string databasePath)
    {
        services.AddDbContext<BotDbContext>(o => o.UseSqlite($"Data Source={databasePath}"));
        services.AddScoped<IUserSettingsRepository, UserSettingsRepository>();
        services.AddScoped<IVacancyRepository, VacancyRepository>();
        services.AddScoped<IMailEventRepository, MailEventRepository>();
        services.AddScoped<ILlmUsageRepository, LlmUsageRepository>();
        return services;
    }

    public static IServiceCollection AddJobSearch(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<JobOptions>(configuration.GetSection(JobOptions.Section));
        services.Configure<GmailOptions>(configuration.GetSection(GmailOptions.Section));

        services.AddHttpClient(GmailMailbox.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<IMailbox, GmailMailbox>();

        services.AddHttpClient(DjinniPageFetcher.HttpClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(20);
                c.DefaultRequestHeaders.UserAgent.ParseAdd(DjinniPageFetcher.UserAgent);
                c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("uk-UA,uk;q=0.9,en;q=0.8");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, UseCookies = false });
        services.AddSingleton<IVacancyPageFetcher, DjinniPageFetcher>();

        // Applying with the owner's Djinni session: no automatic redirects (a redirect to /login means the session expired)
        // and no cookie container (the session cookie is set per request from configuration).
        services.Configure<DjinniOptions>(configuration.GetSection(DjinniOptions.Section));
        services.AddHttpClient(DjinniApplicant.HttpClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(30);
                c.DefaultRequestHeaders.UserAgent.ParseAdd(DjinniPageFetcher.UserAgent);
                c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("uk-UA,uk;q=0.9,en;q=0.8");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                UseCookies = false,
                AllowAutoRedirect = false
            });
        services.AddSingleton<IJobApplicant, DjinniApplicant>();

        var jobs = configuration.GetSection(JobOptions.Section).Get<JobOptions>() ?? new JobOptions();
        if (jobs.DjinniFeeds.Count > 0)
            services.AddSingleton<IVacancyFeed, DjinniRssFeed>();

        if (jobs.DouEnabled && jobs.DouFeeds.Count > 0)
        {
            services.AddHttpClient(DouRssFeed.HttpClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(20);
                c.DefaultRequestHeaders.UserAgent.ParseAdd(DjinniPageFetcher.UserAgent);
            });
            services.AddSingleton<IVacancyFeed, DouRssFeed>();
        }

        services.AddSingleton<ICvRenderer, QuestPdfCvRenderer>();
        services.AddScoped<VacancyScorer>();
        services.AddScoped<DraftWriter>();
        services.AddScoped<ScreeningAnswerer>();
        services.AddScoped<CvTailor>();
        services.AddScoped<VacancyIntake>();
        services.AddScoped<MailSyncService>();
        services.AddScoped<FeedSyncService>();
        services.AddScoped<VacancyRefresher>();
        return services;
    }

    /// <summary>Djinni's official MCP server: OAuth tokens in data/djinni-mcp.json, one client for the whole bot.</summary>
    public static IServiceCollection AddDjinniMcp(this IServiceCollection services, IConfiguration configuration, string dataDirectory)
    {
        services.Configure<DjinniMcpOptions>(configuration.GetSection(DjinniMcpOptions.Section));
        services.AddHttpClient(DjinniMcpClient.HttpClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(60);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("JobHunterBot/1.0 (personal job search assistant)");
        });
        services.AddSingleton(sp => new DjinniMcpTokenStore(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<IOptions<DjinniMcpOptions>>(),
            Path.Combine(dataDirectory, "djinni-mcp.json"),
            sp.GetRequiredService<ILogger<DjinniMcpTokenStore>>()));
        services.AddSingleton<DjinniMcpClient>();
        services.AddSingleton<IDjinniBoard, DjinniMcpBoard>();
        services.AddSingleton<DjinniMarketSnapshot>();

        // «Для мене» from Djinni's own matching, next to the RSS feeds; empty until the account is connected.
        services.AddSingleton<IVacancyFeed, DjinniMcpFeed>();
        return services;
    }

    public static IServiceCollection AddLlm(this IServiceCollection services, IConfiguration configuration, string promptsDirectory)
    {
        services.Configure<OpenAiOptions>(configuration.GetSection(OpenAiOptions.Section));
        services.AddSingleton<IPromptStore>(new FilePromptStore(promptsDirectory));

        // To switch to Claude: replace OpenAiLlmClient with ClaudeLlmClient in the line below.
        services.AddSingleton<LlmBudgetGuard>(sp => ActivatorUtilities.CreateInstance<LlmBudgetGuard>(sp, ActivatorUtilities.CreateInstance<OpenAiLlmClient>(sp)));
        services.AddSingleton<ILlmClient>(sp => sp.GetRequiredService<LlmBudgetGuard>());
        return services;
    }

    public static IServiceCollection AddCoreServices(this IServiceCollection services)
    {
        services.AddSingleton<IClock, SystemClock>();
        return services;
    }
}
