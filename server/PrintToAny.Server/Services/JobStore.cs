using Microsoft.Extensions.Options;

namespace PrintToAny.Server.Services;

/// <summary>
/// Holds the spool bytes on disk. These files ARE the documents, so they are
/// written with a name that reveals nothing, and deleted the moment they are no
/// longer needed - on release, on TTL expiry, or if the database row fails to
/// commit.
/// </summary>
public sealed class JobStore
{
    private readonly string _root;
    private readonly ILogger<JobStore> _log;

    public JobStore(IOptions<ServerOptions> options, ILogger<JobStore> log)
    {
        _root = options.Value.JobStorePath;
        _log = log;
        Directory.CreateDirectory(_root);
    }

    public async Task<string> WriteAsync(Stream content, CancellationToken ct)
    {
        // Opaque filename: the document name is user-controlled and would leak
        // subject matter to anyone who can list the directory.
        var name = $"{Guid.NewGuid():n}.spl";
        var path = Path.Combine(_root, name);

        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                              bufferSize: 81920, useAsync: true);
        await content.CopyToAsync(file, ct);
        return path;
    }

    public async Task<byte[]> ReadAsync(string path, CancellationToken ct) =>
        await File.ReadAllBytesAsync(path, ct);

    public void Delete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            // Worth shouting about: an undeleted file is a document left on disk.
            _log.LogError(ex, "Could not delete job content at {Path}. A document may remain on disk.", path);
        }
    }
}
