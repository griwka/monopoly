using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Alo.Client.Services;

internal static class ProductionServer
{
    internal static readonly Uri Endpoint = new("https://94.141.103.161:8443/");
    private const string RootSha256 = "9ACE11A5682898F9B4A2BCF17E45756C9CCC44AABB499E8AF73902963453232A";

    internal static X509Certificate2 OpenRoot()
    {
        var root = new X509Certificate2(Path.Combine(AppContext.BaseDirectory, "Assets", "server-root.crt"));
        if (Convert.ToHexString(SHA256.HashData(root.RawData)) == RootSha256) return root;
        root.Dispose();
        throw new InvalidOperationException("Сертификат сервера в этой сборке Alo не подтверждён.");
    }
}
