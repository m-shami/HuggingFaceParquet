using System.Net;
using hfparquet.Models;

namespace hfparquet.Services;

public sealed class DownloadWorker(
    DownloadManager manager,
    DownloadFileStore fileStore,
    IHttpClientFactory httpClientFactory,
    ILogger<DownloadWorker> logger) : BackgroundService
{
    public const int MaxAttempts = 4;
    private static readonly TimeSpan ResponseHeaderTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            DownloadJobState job;
            try
            {
                job = await manager.DequeueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Download queue read failed; the worker will retry shortly.");
                try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                continue;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, job.Cancellation.Token);
            var token = linked.Token;
            try
            {
                manager.SetJobStatus(job, "Downloading");
                foreach (var item in manager.GetWorkItems(job))
                {
                    if (token.IsCancellationRequested) break;
                    manager.SetFileStatus(job, item.File.Id, "Downloading");
                    try
                    {
                        var bytes = await DownloadWithRetriesAsync(job, item.File, token);
                        manager.MarkFileCompleted(job, item.File.Id, bytes);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        manager.SetFileStatus(job, item.File.Id, "Cancelled", "Download cancelled.");
                        break;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Giving up on {RepoId}/{Filename}; later files in job {JobId} will still be attempted.",
                            job.RepoId, item.File.Filename, job.Id);
                        manager.SetFileStatus(job, item.File.Id, "Failed", SafeError(ex));
                    }
                }

                if (token.IsCancellationRequested) manager.MarkUnstartedCancelled(job);
                var snapshot = manager.Snapshot(job);
                var failed = snapshot.Files.Count(file => file.Status == "Failed");
                var cancelled = snapshot.Files.Count(file => file.Status == "Cancelled");
                var allCompleted = snapshot.Files.All(file => file.Status == "Completed");
                var finalStatus = token.IsCancellationRequested
                    ? failed > 0 ? "CompletedWithErrors" : "Cancelled"
                    : allCompleted ? "Completed" : "CompletedWithErrors";
                manager.SetJobStatus(job, finalStatus,
                    cancelled > 0 && failed > 0 ? $"{failed} file(s) failed and {cancelled} file(s) were cancelled; other files were allowed to finish." : null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                manager.MarkUnstartedCancelled(job);
                manager.SetJobStatus(job, "Cancelled");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Download job {JobId} failed unexpectedly; the worker will continue with the next job.", job.Id);
                try { manager.SetJobStatus(job, "Failed", SafeError(ex)); }
                catch (Exception statusEx) { logger.LogError(statusEx, "Could not update final status for job {JobId}.", job.Id); }
            }
        }
    }

    private async Task<long> DownloadWithRetriesAsync(DownloadJobState job, ParquetFileDto file, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            manager.SetFileAttempt(job, file.Id, attempt, "Downloading");
            manager.SetFileProgress(job, file.Id, 0, file.Size);
            try
            {
                return await DownloadOneAsync(job, file, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsRetryable(ex))
            {
                if (attempt == MaxAttempts)
                    throw new InvalidOperationException($"Failed after {MaxAttempts} attempts: {SafeError(ex)}", ex);

                var delay = GetRetryDelay(attempt, ex);
                var retryMessage = $"Attempt {attempt}/{MaxAttempts} failed: {SafeError(ex)}. Retrying in {delay.TotalSeconds:0.#}s.";
                logger.LogWarning(ex, "Download attempt {Attempt}/{MaxAttempts} failed for {RepoId}/{Filename}; retrying in {Delay}.",
                    attempt, MaxAttempts, job.RepoId, file.Filename, delay);
                manager.SetFileStatus(job, file.Id, "Retrying", retryMessage);
                await Task.Delay(delay, cancellationToken);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed after {attempt} attempt(s): {SafeError(ex)}", ex);
            }
        }

        throw new InvalidOperationException("The download attempt loop ended unexpectedly.");
    }

    private async Task<long> DownloadOneAsync(DownloadJobState job, ParquetFileDto file, CancellationToken cancellationToken)
    {
        if (!DownloadFileStore.IsAllowedHubUrl(file.Url)) throw new InvalidDataException("The Hub returned a non-HTTPS or non-Hugging Face file URL.");
        var destination = fileStore.GetFinalPath(file);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (fileStore.IsDownloaded(file)) return new FileInfo(destination).Length;

        var partial = destination + ".part";
        var client = httpClientFactory.CreateClient("HuggingFaceFiles");
        var currentUri = new Uri(file.Url, UriKind.Absolute);
        HttpResponseMessage? response = null;

        try
        {
            for (var redirect = 0; redirect <= 8; redirect++)
            {
                if (!DownloadFileStore.IsAllowedDownloadHost(currentUri)) throw new InvalidDataException("The Hugging Face download redirected to an untrusted host.");
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                request.Headers.UserAgent.ParseAdd("HuggingFaceParquetBrowser/1.0");
                response = await SendWithHeaderTimeoutAsync(client, request, cancellationToken);
                if (IsRedirect(response.StatusCode))
                {
                    var location = response.Headers.Location;
                    response.Dispose();
                    response = null;
                    if (location is null || redirect == 8) throw new HttpRequestException("The Hugging Face download returned too many or invalid redirects.");
                    currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    continue;
                }
                break;
            }

            if (response is null) throw new HttpRequestException("The Hugging Face file server did not return a response.");
            if (!response.IsSuccessStatusCode)
            {
                var message = $"The file server returned {(int)response.StatusCode} {response.ReasonPhrase}.";
                if (IsRetryableStatus(response.StatusCode)) throw new HttpRequestException(message, null, response.StatusCode);
                throw new InvalidOperationException(message);
            }

            var totalBytes = response.Content.Headers.ContentLength ?? file.Size;
            manager.SetFileStatus(job, file.Id, "Downloading", totalBytes: totalBytes);

            long received;
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[128 * 1024];
                received = 0;
                while (true)
                {
                    var read = await ReadWithIdleTimeoutAsync(input, buffer.AsMemory(), cancellationToken);
                    if (read == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    received += read;
                    manager.SetFileProgress(job, file.Id, received, totalBytes);
                }
                await output.FlushAsync(cancellationToken);
            }

            if (file.Size is >= 0 && received != file.Size.Value)
                throw new InvalidDataException($"The downloaded length ({received:N0} bytes) did not match the Hub's expected size ({file.Size.Value:N0} bytes). The incomplete file was discarded.");

            await ReplacePartialAsync(partial, destination, cancellationToken);
            return received;
        }
        catch
        {
            try { if (File.Exists(partial)) File.Delete(partial); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
        finally
        {
            response?.Dispose();
        }
    }

    private static async Task<HttpResponseMessage> SendWithHeaderTimeoutAsync(HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ResponseHeaderTimeout);
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The file server did not respond within {ResponseHeaderTimeout.TotalSeconds:0} seconds.");
        }
    }

    private static async Task<int> ReadWithIdleTimeoutAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadIdleTimeout);
        try
        {
            return await stream.ReadAsync(buffer, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No file data arrived for {ReadIdleTimeout.TotalMinutes:0} minutes.");
        }
    }

    private static async Task ReplacePartialAsync(string partial, string destination, CancellationToken cancellationToken)
    {
        const int attempts = 8;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                File.Move(partial, destination, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < attempts)
            {
                await Task.Delay(50 * attempt, cancellationToken);
            }
        }
    }

    private static TimeSpan GetRetryDelay(int attempt, Exception exception)
    {
        var baseMilliseconds = Math.Min(15_000, 1_000 * Math.Pow(2, attempt - 1));
        var jitterMilliseconds = Random.Shared.Next(0, 501);
        return TimeSpan.FromMilliseconds(baseMilliseconds + jitterMilliseconds);
    }

    private static bool IsRetryable(Exception exception)
    {
        if (exception is HttpRequestException httpRequest)
            return httpRequest.StatusCode is null || IsRetryableStatus(httpRequest.StatusCode.Value);
        if (exception is TimeoutException or IOException) return true;
        if (exception is InvalidDataException invalidData)
            return invalidData.Message.StartsWith("The downloaded length", StringComparison.Ordinal);
        return false;
    }

    private static bool IsRetryableStatus(HttpStatusCode statusCode) => statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)statusCode >= 500;

    private static bool IsRedirect(HttpStatusCode code) => code is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect
        or HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static string SafeError(Exception exception)
    {
        var message = exception.Message;
        return message.Length <= 300 ? message : message[..300] + "…";
    }
}
