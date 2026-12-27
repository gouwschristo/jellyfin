using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SMBLibrary;

namespace Jellyfin.Server.Android;

internal sealed class SmbGateway : IAsyncDisposable
{
    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4",
        [".mkv"] = "video/x-matroska",
        [".webm"] = "video/webm",
        [".mov"] = "video/quicktime",
        [".avi"] = "video/x-msvideo",
        [".wmv"] = "video/x-ms-wmv",
        [".flv"] = "video/x-flv",
        [".mpg"] = "video/mpeg",
        [".mpeg"] = "video/mpeg",
        [".ts"] = "video/mp2t",
        [".m2ts"] = "video/mp2t",
        [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4",
        [".aac"] = "audio/aac",
        [".flac"] = "audio/flac",
        [".ogg"] = "audio/ogg",
        [".oga"] = "audio/ogg",
        [".opus"] = "audio/ogg",
        [".wav"] = "audio/wav",
        [".wma"] = "audio/x-ms-wma",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp"
    };

    private readonly WebApplication _application;

    private SmbGateway(WebApplication application, int port)
    {
        _application = application;
        Port = port;
    }

    public int Port { get; }

    public static async Task<SmbGateway> StartAsync(Context context, SmbConfiguration configuration, CancellationToken cancellationToken)
    {
        var port = FindAvailablePort(configuration.GatewayPort);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.ListenAnyIP(port);
        });

        var application = builder.Build();
        application.MapMethods("/smb/{token}/{shareId}", ["GET", "HEAD"], HandleRequestAsync);
        await application.StartAsync(cancellationToken).ConfigureAwait(false);
        return new SmbGateway(application, port);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _application.StopAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort shutdown.
        }

        await _application.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task HandleRequestAsync(HttpContext httpContext)
    {
        var context = global::Android.App.Application.Context;
        var configuration = SmbConfigStore.Load(context);
        var token = httpContext.Request.RouteValues["token"]?.ToString() ?? string.Empty;
        if (!TokensMatch(token, configuration.Token))
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var shareId = httpContext.Request.RouteValues["shareId"]?.ToString() ?? string.Empty;
        var share = configuration.Shares.FirstOrDefault(item => string.Equals(item.Id, shareId, StringComparison.Ordinal));
        if (share is null)
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var relativePath = httpContext.Request.Query["path"].ToString();
        if (!IsSafeRelativePath(relativePath))
        {
            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        try
        {
            using var connection = SmbConnection.Connect(share);
            var status = connection.Store.CreateFile(
                out var handle,
                out _,
                SmbConnection.ToSmbPath(relativePath),
                AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
                SMBLibrary.FileAttributes.Normal,
                ShareAccess.Read,
                CreateDisposition.FILE_OPEN,
                CreateOptions.FILE_NON_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT,
                null);
            if (status != NTStatus.STATUS_SUCCESS || handle is null)
            {
                httpContext.Response.StatusCode = status == NTStatus.STATUS_OBJECT_NAME_NOT_FOUND
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status502BadGateway;
                return;
            }

            try
            {
                status = connection.Store.GetFileInformation(out var information, handle, FileInformationClass.FileStandardInformation);
                if (status != NTStatus.STATUS_SUCCESS || information is not FileStandardInformation standardInformation)
                {
                    httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
                    return;
                }

                await StreamFileAsync(httpContext, connection, handle, standardInformation.EndOfFile, relativePath).ConfigureAwait(false);
            }
            finally
            {
                connection.Store.CloseFile(handle);
            }
        }
        catch (Exception)
        {
            if (!httpContext.Response.HasStarted)
            {
                httpContext.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }

    private static async Task StreamFileAsync(
        HttpContext httpContext,
        SmbConnection connection,
        object handle,
        long fileLength,
        string relativePath)
    {
        var start = 0L;
        var end = fileLength - 1;
        var partial = false;
        var rangeHeader = httpContext.Request.Headers.Range.ToString();
        if (!string.IsNullOrWhiteSpace(rangeHeader))
        {
            if (!TryParseRange(rangeHeader, fileLength, out start, out end))
            {
                httpContext.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                httpContext.Response.Headers.ContentRange = $"bytes */{fileLength}";
                return;
            }

            partial = true;
        }

        httpContext.Response.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        httpContext.Response.ContentType = GetContentType(relativePath);
        httpContext.Response.Headers.AcceptRanges = "bytes";
        httpContext.Response.ContentLength = Math.Max(0, end - start + 1);
        if (partial)
        {
            httpContext.Response.Headers.ContentRange = $"bytes {start}-{end}/{fileLength}";
        }

        if (httpContext.Request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase) || fileLength == 0)
        {
            return;
        }

        var cancellationToken = httpContext.RequestAborted;
        var maxReadSize = (int)Math.Min(256 * 1024, Math.Min(connection.Store.MaxReadSize, int.MaxValue));
        var position = start;
        var remaining = end - start + 1;
        while (remaining > 0 && !cancellationToken.IsCancellationRequested)
        {
            var requested = (int)Math.Min(remaining, maxReadSize);
            var status = connection.Store.ReadFile(out var data, handle, position, requested);
            if (status != NTStatus.STATUS_SUCCESS || data is null || data.Length == 0)
            {
                break;
            }

            var count = Math.Min(data.Length, requested);
            await httpContext.Response.Body.WriteAsync(data.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            position += count;
            remaining -= count;
        }
    }

    private static bool TryParseRange(string header, long length, out long start, out long end)
    {
        start = 0;
        end = length - 1;
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || length <= 0)
        {
            return false;
        }

        var range = header[6..].Split(',')[0].Trim();
        var separator = range.IndexOf('-', StringComparison.Ordinal);
        if (separator < 0)
        {
            return false;
        }

        var startText = range[..separator].Trim();
        var endText = range[(separator + 1)..].Trim();
        if (startText.Length == 0)
        {
            if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var suffixLength) || suffixLength <= 0)
            {
                return false;
            }

            start = Math.Max(0, length - suffixLength);
            end = length - 1;
            return true;
        }

        if (!long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start < 0 || start >= length)
        {
            return false;
        }

        if (endText.Length > 0)
        {
            if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start)
            {
                return false;
            }

            end = Math.Min(end, length - 1);
        }
        else
        {
            end = length - 1;
        }

        return true;
    }

    private static bool IsSafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] == '/' || path.Contains('\\', StringComparison.Ordinal) || path.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    private static string GetContentType(string path)
    {
        var extension = Path.GetExtension(path);
        return ContentTypes.TryGetValue(extension, out var contentType) ? contentType : "application/octet-stream";
    }

    private static bool TokensMatch(string provided, string expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected))
        {
            return false;
        }

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedHash);
    }

    private static int FindAvailablePort(int preferredPort)
    {
        var start = preferredPort is >= 1024 and <= 65535 ? preferredPort : 8097;
        for (var port = start; port < start + 20 && port <= 65535; port++)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                return port;
            }
            catch (SocketException)
            {
                // Try the next port.
            }
        }

        using var ephemeral = new TcpListener(IPAddress.Loopback, 0);
        ephemeral.Start();
        return ((IPEndPoint)ephemeral.LocalEndpoint).Port;
    }
}
