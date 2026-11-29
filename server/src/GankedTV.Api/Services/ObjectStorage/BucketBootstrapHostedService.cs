using Amazon.Runtime;
using Microsoft.Extensions.Options;

namespace GankedTV.Api.Services.ObjectStorage;

public sealed class BucketBootstrapHostedService : IHostedService
{
    private readonly IObjectStorageService _storage;
    private readonly S3Options _options;
    private readonly ILogger<BucketBootstrapHostedService> _logger;

    // Storage that starts alongside the API (a host reboot restarts both at once, whatever
    // depends_on says) answers 503 "Server not initialized yet" for a few seconds.
    internal TimeSpan RetryWindow { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan FirstRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    public BucketBootstrapHostedService(
        IObjectStorageService storage,
        IOptions<S3Options> options,
        ILogger<BucketBootstrapHostedService> logger)
    {
        _storage = storage;
        _options = options.Value;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + RetryWindow;
        // Cuts off a storage call still running at the deadline; the retry check covers the delays.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(RetryWindow);
        var delay = FirstRetryDelay;
        while (true)
        {
            try
            {
                await _storage.EnsureBucketsAsync(budget.Token);
                _logger.LogInformation(
                    "Object storage ready at {Endpoint} (buckets: {Clips}, {Thumbnails})",
                    _options.Endpoint, _options.ClipsBucket, _options.ThumbnailsBucket);
                return;
            }
            catch when (cancellationToken.IsCancellationRequested)
            {
                // Host shutdown, not a storage failure.
                throw;
            }
            catch (Exception ex) when (IsTransient(ex) && DateTime.UtcNow + delay < deadline)
            {
                _logger.LogWarning(ex, "Object storage not ready yet; retrying in {Delay}", delay);
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "Failed to bootstrap object storage buckets — aborting startup");
                throw;
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // A 5xx or no response at all can clear up on its own; a 4xx (bad credentials, no access) or
    // a 501 (unsupported operation) won't.
    private static bool IsTransient(Exception ex) => ex switch
    {
        AmazonServiceException { StatusCode: var status } => (int)status is 500 or 502 or 503 or 504,
        // Connection refused or reset, or a timeout (the SDK unwraps an HttpClient timeout to its
        // inner TimeoutException): the caller already ruled out host shutdown.
        HttpRequestException or IOException or OperationCanceledException or TimeoutException => true,
        _ => false,
    };
}
