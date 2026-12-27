using SMBLibrary;
using SMBLibrary.Client;

namespace Jellyfin.Server.Android;

internal sealed class SmbConnection : IDisposable
{
    private readonly SMB2Client _client;

    private SmbConnection(SMB2Client client, ISMBFileStore store)
    {
        _client = client;
        Store = store;
    }

    public ISMBFileStore Store { get; }

    public static SmbConnection Connect(SmbShare share)
    {
        var client = new SMB2Client(responseTimeoutInMilliseconds: 15000, enableSMB311Support: false, resolveDfsNamespace: false);
        try
        {
            if (!client.Connect(share.Host, SMBTransportType.DirectTCPTransport))
            {
                throw new IOException($"Unable to connect to SMB server '{share.Host}'.");
            }

            var status = client.Login(share.Domain ?? string.Empty, share.Username ?? string.Empty, share.Password ?? string.Empty);
            if (status != NTStatus.STATUS_SUCCESS)
            {
                throw new IOException($"SMB login failed for '{share.Host}' ({status}).");
            }

            var store = client.TreeConnect(share.Share, out status);
            if (store is null || status != NTStatus.STATUS_SUCCESS)
            {
                throw new IOException($"Unable to connect to SMB share '{share.Share}' on '{share.Host}' ({status}).");
            }

            return new SmbConnection(client, store);
        }
        catch
        {
            try
            {
                client.Disconnect();
            }
            catch
            {
                // Ignore cleanup failures.
            }

            throw;
        }
    }

    public static string ToSmbPath(string relativePath)
        => relativePath.Replace('/', '\\').Trim('\\');

    public void Dispose()
    {
        try
        {
            Store.Disconnect();
        }
        catch
        {
            // Ignore cleanup failures.
        }

        try
        {
            _client.Logoff();
        }
        catch
        {
            // Ignore cleanup failures.
        }

        try
        {
            _client.Disconnect();
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }
}
