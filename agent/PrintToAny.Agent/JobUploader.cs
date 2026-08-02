using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PrintToAny.Agent;

/// <summary>
/// Sends captured jobs to the server. One endpoint, upload only - the server
/// owns releasing, because it holds both the bytes and the printer queues.
/// </summary>
public sealed class JobUploader
{
    private readonly HttpClient _http;
    private readonly AgentOptions _options;
    private readonly ILogger<JobUploader> _log;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public JobUploader(HttpClient http, IOptions<AgentOptions> options, ILogger<JobUploader> log)
    {
        _options = options.Value;
        _log = log;
        _http = http;
        _http.BaseAddress = new Uri(_options.ServerUrl.TrimEnd('/') + "/");
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        _http.Timeout = TimeSpan.FromMinutes(5);
    }

    /// <summary>
    /// Returns true only when the server has durably accepted the job. Any other
    /// outcome must leave the job in the queue so the next tick retries it.
    /// </summary>
    public async Task<bool> TryUploadAsync(PtaSpool.JobDetail detail, byte[] content, CancellationToken ct)
    {
        var metadata = new JobMetadata
        {
            Submitter = detail.UserName,
            Document = detail.Document,
            MachineName = detail.MachineName,
            Datatype = detail.Datatype,
            SourceDriver = detail.DriverName,
            Pages = (int)detail.TotalPages,
            Bytes = content.Length,
            CapturedUtc = DateTimeOffset.UtcNow,
            PageSetup = detail.Setup is null ? null : new PageSetupDto
            {
                Fields = detail.Setup.Fields,
                Orientation = detail.Setup.Orientation,
                PaperSize = detail.Setup.PaperSize,
                PaperLength = detail.Setup.PaperLength,
                PaperWidth = detail.Setup.PaperWidth,
                Scale = detail.Setup.Scale,
                Copies = detail.Setup.Copies,
                PrintQuality = detail.Setup.PrintQuality,
                Color = detail.Setup.Color,
                Duplex = detail.Setup.Duplex,
                Collate = detail.Setup.Collate,
                FormName = detail.Setup.FormName
            }
        };

        using var form = new MultipartFormDataContent();

        var metaJson = JsonSerializer.Serialize(metadata, JsonOpts);
        var metaPart = new StringContent(metaJson, Encoding.UTF8, "application/json");
        form.Add(metaPart, "metadata");

        var contentPart = new ByteArrayContent(content);
        contentPart.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(contentPart, "content", $"job-{detail.JobId}.prn");

        try
        {
            using var response = await _http.PostAsync("api/jobs", form, ct);

            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                _log.LogInformation(
                    "Uploaded job {JobId} ({Bytes:N0} bytes) for {Submitter}: {Status} {Body}",
                    detail.JobId, content.Length, detail.UserName, (int)response.StatusCode, Truncate(body, 200));
                return true;
            }

            // 4xx other than 429 will not fix itself by retrying the same bytes.
            // Say so loudly rather than looping on it forever, but still leave the
            // job queued - discarding someone's document on a server error is worse
            // than a stuck queue somebody can see and report.
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            bool permanent = (int)response.StatusCode is >= 400 and < 500
                             && response.StatusCode != HttpStatusCode.TooManyRequests;

            _log.Log(permanent ? LogLevel.Error : LogLevel.Warning,
                "Upload of job {JobId} rejected: {Status} {Reason}. {Note} Body: {Body}",
                detail.JobId, (int)response.StatusCode, response.ReasonPhrase,
                permanent ? "Will keep retrying but this looks permanent - check the API key and server logs." : "Will retry.",
                Truncate(errorBody, 300));

            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Expected whenever the machine is off-network. Not an error: the
            // paused queue holds the job until connectivity returns.
            _log.LogInformation("Server unreachable, job {JobId} stays queued: {Message}",
                detail.JobId, ex.Message);
            return false;
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + "...";

    private sealed class JobMetadata
    {
        public string? Submitter { get; set; }
        public string? Document { get; set; }
        public string? MachineName { get; set; }
        public string? Datatype { get; set; }
        public string? SourceDriver { get; set; }
        public int Pages { get; set; }
        public int Bytes { get; set; }
        public DateTimeOffset CapturedUtc { get; set; }
        public PageSetupDto? PageSetup { get; set; }
    }

    /// <summary>
    /// Portable DEVMODE fields. Carried so release can reproduce the submitted
    /// page setup - without this a landscape A4 document prints portrait Letter
    /// against the target queue's defaults.
    /// </summary>
    private sealed class PageSetupDto
    {
        public int Fields { get; set; }
        public short Orientation { get; set; }
        public short PaperSize { get; set; }
        public short PaperLength { get; set; }
        public short PaperWidth { get; set; }
        public short Scale { get; set; }
        public short Copies { get; set; }
        public short PrintQuality { get; set; }
        public short Color { get; set; }
        public short Duplex { get; set; }
        public short Collate { get; set; }
        public string? FormName { get; set; }
    }
}
