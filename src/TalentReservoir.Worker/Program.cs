using TalentReservoir.Infrastructure.Social;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Media;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Logging;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Worker;

// Container health probe: the heartbeat file must have been written in the last 60 s.
if (args is ["healthcheck"])
{
    var file = new FileInfo(DependencyReporter.HeartbeatFile);
    return file.Exists && DateTime.UtcNow - file.LastWriteTimeUtc < TimeSpan.FromSeconds(60) ? 0 : 1;
}

var builder = Host.CreateApplicationBuilder(args);
Serilog.SerilogServiceCollectionExtensions.AddSerilog(builder.Services, (_, c) => LoggingSetup.Configure(c, builder.Configuration, "worker"));
builder.Services.AddTalentReservoirInfrastructure(builder.Configuration, builder.Environment);
var settings = TalentReservoirSettings.From(builder.Configuration, allowPlainSecrets: builder.Environment.IsDevelopment());
builder.Services.AddEmailSending(settings, builder.Environment);
builder.Services.AddMailIngestion(settings);
builder.Services.AddHostedService<MailPollingService>();
builder.Services.AddHostedService<DependencyReporter>();
builder.Services.AddHostedService<EmailOutboxService>();
builder.Services.AddMediaProcessing();
builder.Services.AddHostedService<MediaAssetService>();
builder.Services.AddThreatPipeline(settings.Pipeline);
builder.Services.AddHostedService<PipelineService>();
builder.Services.AddHostedService<LlmBatchService>();
builder.Services.AddHostedService<SearchIndexerService>();
builder.Services.AddSocialPublishing();
builder.Services.AddHostedService<SocialService>();
builder.Services.AddHostedService<FileLifecycleService>();
builder.Services.AddHostedService<SavedSearchDigestService>();

await builder.Build().RunAsync();
return 0;
