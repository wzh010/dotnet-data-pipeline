using Microsoft.Extensions.Options;
using ScrapePipeline.Web;
using ScrapePipeline.Worker;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<CrawlerSettings>(builder.Configuration.GetSection(CrawlerSettings.Section));
Composition.Register(builder.Services);

using var host = builder.Build();

// The profile is resolved here rather than left to the hosted service so that a bad
// recipe fails in the first second with its list of problems, instead of after the
// host has started and the operator has waited for a crawl that never began.
try
{
    _ = host.Services.GetRequiredService<ScrapeProfile>();
}
catch (ProfileValidationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 64;
}

await host.RunAsync();

return host.Services.GetRequiredService<RunOutcome>().ExitCode;
