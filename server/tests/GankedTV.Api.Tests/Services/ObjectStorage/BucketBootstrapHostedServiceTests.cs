using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using FluentAssertions;
using GankedTV.Api.Services.ObjectStorage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace GankedTV.Api.Tests.Services.ObjectStorage;

public class BucketBootstrapHostedServiceTests
{
    private static BucketBootstrapHostedService Build(
        IObjectStorageService storage, TimeSpan? retryWindow = null)
    {
        var opts = Options.Create(new S3Options
        {
            Endpoint = "http://minio:9000",
            AccessKey = "k",
            SecretKey = "s",
            ClipsBucket = "clips",
            ThumbnailsBucket = "thumbnails",
        });
        return new BucketBootstrapHostedService(storage, opts, NullLogger<BucketBootstrapHostedService>.Instance)
        {
            RetryWindow = retryWindow ?? TimeSpan.FromSeconds(5),
            FirstRetryDelay = TimeSpan.FromMilliseconds(1),
        };
    }

    // What AIStor/MinIO answers while it is still starting, as the S3 SDK surfaces it.
    private static AmazonS3Exception NotInitialized() => new(
        "Server not initialized yet, please try again.",
        ErrorType.Receiver, "XMinioServerNotInitialized", "req-1", HttpStatusCode.ServiceUnavailable);

    private static void FailThenSucceed(IObjectStorageService storage, params Exception[] failures)
    {
        var calls = 0;
        storage.EnsureBucketsAsync(Arg.Any<CancellationToken>())
            .Returns(_ => calls < failures.Length ? Task.FromException(failures[calls++]) : Task.CompletedTask);
    }

    [Fact]
    public async Task StartAsync_InvokesEnsureBucketsAsyncOnceWithToken()
    {
        var storage = Substitute.For<IObjectStorageService>();
        var cts = new CancellationTokenSource();

        await Build(storage).StartAsync(cts.Token);

        await storage.Received(1).EnsureBucketsAsync(cts.Token);
    }

    [Fact]
    public async Task StartAsync_PropagatesFailureAfterLoggingCritical()
    {
        var storage = Substitute.For<IObjectStorageService>();
        storage.EnsureBucketsAsync(Arg.Any<CancellationToken>())
            .Returns<Task>(_ => Task.FromException(new InvalidOperationException("minio down")));

        var act = async () => await Build(storage).StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("minio down");
    }

    [Fact]
    public async Task StopAsync_IsNoOp()
    {
        var storage = Substitute.For<IObjectStorageService>();

        await Build(storage).StopAsync(CancellationToken.None);

        await storage.DidNotReceive().EnsureBucketsAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StartAsync_RetriesWhileStorageIsStillStarting()
    {
        var storage = Substitute.For<IObjectStorageService>();
        // The SDK throws the bare HttpRequestException on a refused connection.
        FailThenSucceed(storage,
            new HttpRequestException("Connection refused (minio:9000)"),
            NotInitialized(),
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        await Build(storage).StartAsync(CancellationToken.None);

        await storage.Received(4).EnsureBucketsAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)] // wrong credentials
    [InlineData(HttpStatusCode.NotImplemented)] // a backend without some S3 call
    public async Task StartAsync_FailsFastOnAnErrorThatWontClearUp(HttpStatusCode status)
    {
        var storage = Substitute.For<IObjectStorageService>();
        FailThenSucceed(storage, new AmazonS3Exception("nope", ErrorType.Sender, "Code", "req-1", status));

        var act = async () => await Build(storage).StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<AmazonS3Exception>().Where(e => e.StatusCode == status);
        await storage.Received(1).EnsureBucketsAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StartAsync_GivesUpWhenStorageStaysDownPastTheWindow()
    {
        var storage = Substitute.For<IObjectStorageService>();
        storage.EnsureBucketsAsync(Arg.Any<CancellationToken>())
            .Returns<Task>(_ => Task.FromException(NotInitialized()));

        var act = async () => await Build(storage, TimeSpan.FromMilliseconds(100)).StartAsync(CancellationToken.None);

        await act.Should().ThrowAsync<AmazonS3Exception>().WithMessage("Server not initialized yet*");
        storage.ReceivedCalls().Count().Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task StartAsync_StopsRetryingWhenTheHostShutsDown()
    {
        var storage = Substitute.For<IObjectStorageService>();
        using var cts = new CancellationTokenSource();
        storage.EnsureBucketsAsync(Arg.Any<CancellationToken>())
            .Returns<Task>(_ =>
            {
                cts.Cancel();
                return Task.FromException(NotInitialized());
            });

        var act = async () => await Build(storage).StartAsync(cts.Token);

        await act.Should().ThrowAsync<AmazonS3Exception>();
        await storage.Received(1).EnsureBucketsAsync(Arg.Any<CancellationToken>());
    }
}
