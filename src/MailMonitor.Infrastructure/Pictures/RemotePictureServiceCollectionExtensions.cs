using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using MailMonitor.Core.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MailMonitor.Infrastructure.Pictures;

public static class RemotePictureServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IRemotePictureLoader"/>. The HTTP client says nothing about the application or the user, connects
    /// directly (a proxy would resolve names itself and defeat the address check) and has the factory's request logging removed.
    /// </summary>
    public static IServiceCollection AddRemotePictures(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IRemotePictureLoader, RemotePictureLoader>();
        services.AddHttpClient(RemotePictureLoader.HttpClientName, client =>
            {
                client.Timeout = RemotePictureLoader.Timeout + TimeSpan.FromSeconds(5);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
                client.DefaultRequestHeaders.Accept.ParseAdd("image/webp, image/png, image/jpeg, image/gif");
            })
            .ConfigurePrimaryHttpMessageHandler(CreateHandler)
            .RemoveAllLoggers();
        return services;
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = RemotePictureLoader.Timeout,
        MaxConnectionsPerServer = 6,
        MaxResponseHeadersLength = 64,
        SslOptions =
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,

            // A certificate can name addresses for missing issuers and revocation lists. The operating system would request them
            // itself, past the address check, so they are not used. The certificate is still validated.
            CertificateChainPolicy = new X509ChainPolicy
            {
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck,
            },
        },
        ConnectCallback = RemotePictureLoader.ConnectAsync,
        ActivityHeadersPropagator = null,
    };
}
