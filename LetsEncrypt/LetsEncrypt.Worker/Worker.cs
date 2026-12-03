using Certes;
using LetsEncrypt.Managers.Interfaces;
using LetsEncrypt.Worker.Processing;
using System.Diagnostics;

namespace LetsEncrypt.Worker
{
    public class Worker : BackgroundService
    {
        private readonly IServiceScopeFactory _serviceScopeFactory;
        private readonly ICertificateEntryManager _certificateEntryManager;
        private readonly ILogger<Worker> _logger;
        private readonly IConfiguration _configuration;

        public Worker(
            IServiceScopeFactory serviceScopeFactory,
            ILogger<Worker> logger,
            IConfiguration configuration)
        {
            _serviceScopeFactory = serviceScopeFactory;
            _logger = logger;
            _configuration = configuration;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var serviceScope = _serviceScopeFactory.CreateAsyncScope();
                var certificateEntryManager = serviceScope.ServiceProvider.GetRequiredService<ICertificateEntryManager>();
                var certificateProcessor = serviceScope.ServiceProvider.GetRequiredService<CertificateProcessor>();

                _logger.LogInformation("==================================================================");
                _logger.LogInformation("Worker run started at: {time}", DateTimeOffset.Now);

                var delay = 0;
                var processed = 0;
                var skipped = 0;
                var failed = 0;

                try
                {
                    var stopwatch = Stopwatch.StartNew();
                    var intervalMinutes = _configuration.GetValue<int>("WORKER_INTERVAL");
                    delay = intervalMinutes * 1000 * 60;
                    var certificateEntries = await certificateEntryManager.GetCertificateEntries();

                    _logger.LogInformation("Found {Count} certificate entr(y/ies) in the database (interval: {Interval} minutes)",
                        certificateEntries.Count, intervalMinutes);

                    foreach (var certificateEntry in certificateEntries)
                    {
                        _logger.LogInformation("------------------------------------------------------------------");
                        _logger.LogInformation("Verifying '{Domain}' (id: {Id}, stored expiry: {ExpiresOn}, last error: {LastError})",
                            certificateEntry.DomainName, certificateEntry.Id,
                            certificateEntry.ExpiresOn?.ToString("u") ?? "<none>",
                            certificateEntry.LastError ?? "<none>");

                        if (certificateEntry.ExpiresOn == null || certificateEntry.ExpiresOn < DateTime.UtcNow.Date.AddDays(30))
                        {
                            _logger.LogInformation("'{Domain}' has no expiry or expires within 30 days, processing...", certificateEntry.DomainName);

                            try
                            {
                                await certificateProcessor.Process(certificateEntry);
                                certificateEntry.LastError = null;
                                processed++;
                            }
                            catch (AcmeRequestException ex)
                            {
                                failed++;
                                certificateEntry.LastError = ex.Error?.Detail ?? ex.Message;
                                _logger.LogError(ex,
                                    "ACME error while processing '{Domain}': {ErrorDetail} (type: {ErrorType}, HTTP status: {ErrorStatus})",
                                    certificateEntry.DomainName, ex.Error?.Detail ?? ex.Message, ex.Error?.Type, ex.Error?.Status);
                            }
                            catch (Exception ex)
                            {
                                failed++;
                                certificateEntry.LastError = ex.Message;
                                _logger.LogError(ex, "Error while processing '{Domain}': {ExceptionType}: {ExceptionMessage}",
                                    certificateEntry.DomainName, ex.GetType().Name, ex.Message);
                            }

                            await certificateEntryManager.UpdateCertificateEntry(certificateEntry);
                            _logger.LogInformation("Saved '{Domain}' (expires: {ExpiresOn}, renewed: {RenewedOn}, last error: {LastError})",
                                certificateEntry.DomainName,
                                certificateEntry.ExpiresOn?.ToString("u") ?? "<none>",
                                certificateEntry.RenewedOn?.ToString("u") ?? "<never>",
                                certificateEntry.LastError ?? "<none>");

                            await Task.Delay(1000);
                        }
                        else
                        {
                            skipped++;
                            _logger.LogInformation("'{Domain}' is valid until {ExpiresOn:u} ({DaysLeft} days left), skipping.",
                                certificateEntry.DomainName, certificateEntry.ExpiresOn, (int)(certificateEntry.ExpiresOn.Value - DateTime.UtcNow).TotalDays);
                        }
                    }

                    stopwatch.Stop();

                    _logger.LogInformation("------------------------------------------------------------------");
                    _logger.LogInformation("Run summary: {Processed} succeeded, {Failed} failed, {Skipped} skipped, took {ElapsedSeconds:F1}s",
                        processed, failed, skipped, stopwatch.Elapsed.TotalSeconds);

                    delay -= (int)stopwatch.ElapsedMilliseconds;
                    delay = delay < 0 ? 0 : delay;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unhandled exception: {ExceptionMessage}", ex.Message);
                }

                _logger.LogInformation("Worker run finished at: {time}, next run at: {nextRun}",
                    DateTimeOffset.Now, DateTimeOffset.Now.AddMilliseconds(delay));

                await Task.Delay(delay, stoppingToken);
            }
        }
    }
}