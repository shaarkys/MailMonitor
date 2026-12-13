using System.Globalization;
using System.Xml;
using MailMonitor.Core.Accounts;
using MailMonitor.Core.AccountSetup;

namespace MailMonitor.Infrastructure.AccountDiscovery;

/// <summary>Authentication methods recognized in a Thunderbird autoconfig document.</summary>
[Flags]
internal enum AutoconfigAuth
{
    None = 0,

    /// <summary><c>password-cleartext</c> (or its legacy alias <c>plain</c>); sent only inside TLS.</summary>
    Password = 1,

    /// <summary><c>OAuth2</c>; usable only if the OAuth registry knows the host.</summary>
    OAuth2 = 2,
}

/// <summary>One accepted incoming server from an autoconfig document.</summary>
internal sealed record AutoconfigServer(
    MailProtocol Protocol,
    string Host,
    int Port,
    TransportSecurity Security,
    AutoconfigAuth Authentication,
    string? UserNameTemplate);

internal sealed record AutoconfigParseResult(
    bool IsValidDocument,
    IReadOnlyList<AutoconfigServer> Servers,
    IReadOnlyList<string> Warnings)
{
    public static AutoconfigParseResult Invalid(string reason) => new(false, [], [reason]);
}

/// <summary>
/// Hardened parser for the Thunderbird <c>clientConfig version="1.1"</c> format. The input is
/// untrusted: DTDs are prohibited (XXE, billion laughs), no resolver is used, the document size is
/// capped, entries with <c>socketType=plain</c> or unknown values are dropped, and the
/// <c>oAuth2</c> element (issuer, endpoints, scopes) is ignored by design (ADR 0015 item 9).
/// </summary>
internal static class AutoconfigXmlParser
{
    public const int MaxDocumentCharacters = 256 * 1024;
    public const int MaxServersInspected = 32;
    private const int MaxTemplateLength = 256;

    public static AutoconfigParseResult Parse(string xml, string emailDomain)
    {
        ArgumentNullException.ThrowIfNull(xml);
        ArgumentNullException.ThrowIfNull(emailDomain);

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDocumentCharacters,
            MaxCharactersFromEntities = 0,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
            CloseInput = true,
        };

        // DTDs are prohibited by the reader settings as well; this check only yields a precise reason
        // code independent of the (localized) XmlException message.
        if (xml.Contains("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) || xml.Contains("<!ENTITY", StringComparison.OrdinalIgnoreCase))
        {
            return AutoconfigParseResult.Invalid(DiscoveryStepDetails.DtdProhibited);
        }

        var servers = new List<AutoconfigServer>();
        var warnings = new List<string>();
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "clientConfig")
            {
                return AutoconfigParseResult.Invalid(DiscoveryStepDetails.InvalidXml);
            }

            var sawProvider = false;
            var inspected = 0;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (reader.LocalName == "emailProvider")
                {
                    sawProvider = true;
                }
                else if (reader.LocalName == "oAuth2")
                {
                    // Discovered OAuth metadata is never trusted (autoconfig.md section 4 rule 3).
                    warnings.Add(DiscoveryStepDetails.DiscoveredOAuthIgnored);
                }
                else if (reader.LocalName == "incomingServer" && sawProvider)
                {
                    if (++inspected > MaxServersInspected)
                    {
                        break;
                    }

                    var type = reader.GetAttribute("type");
                    using var subtree = reader.ReadSubtree();
                    var raw = ReadServer(subtree);
                    var server = Convert(type, raw, emailDomain, warnings);
                    if (server is not null)
                    {
                        servers.Add(server);
                    }
                }
            }

            if (!sawProvider)
            {
                return AutoconfigParseResult.Invalid(DiscoveryStepDetails.InvalidXml);
            }
        }
        catch (XmlException)
        {
            return AutoconfigParseResult.Invalid(DiscoveryStepDetails.InvalidXml);
        }

        return new AutoconfigParseResult(true, servers, [.. warnings.Distinct(StringComparer.Ordinal)]);
    }

    private sealed class RawServer
    {
        public string? Hostname { get; set; }

        public string? Port { get; set; }

        public string? SocketType { get; set; }

        public string? UserName { get; set; }

        public List<string> Authentication { get; } = [];
    }

    private static RawServer ReadServer(XmlReader subtree)
    {
        var raw = new RawServer();
        subtree.Read(); // the incomingServer element itself
        subtree.Read(); // its first child (or the end of the subtree)
        while (!subtree.EOF)
        {
            if (subtree.NodeType != XmlNodeType.Element || subtree.Depth != 1)
            {
                subtree.Read();
                continue;
            }

            // ReadElementContentAsString and Skip both advance past the element.
            switch (subtree.LocalName)
            {
                case "hostname":
                    raw.Hostname = subtree.ReadElementContentAsString();
                    break;
                case "port":
                    raw.Port = subtree.ReadElementContentAsString();
                    break;
                case "socketType":
                    raw.SocketType = subtree.ReadElementContentAsString();
                    break;
                case "username":
                    raw.UserName = subtree.ReadElementContentAsString();
                    break;
                case "authentication" when raw.Authentication.Count < 16:
                    raw.Authentication.Add(subtree.ReadElementContentAsString());
                    break;
                default:
                    subtree.Skip();
                    break;
            }
        }

        return raw;
    }

    private static AutoconfigServer? Convert(string? type, RawServer raw, string emailDomain, List<string> warnings)
    {
        MailProtocol protocol;
        switch (type?.Trim().ToLowerInvariant())
        {
            case "imap":
                protocol = MailProtocol.Imap;
                break;
            case "pop3":
                protocol = MailProtocol.Pop3;
                break;
            default:
                // Exchange/EWS/JMAP and other types are not supported; skip silently.
                return null;
        }

        TransportSecurity security;
        switch (raw.SocketType?.Trim().ToUpperInvariant())
        {
            case "SSL":
                security = TransportSecurity.ImplicitTls;
                break;
            case "STARTTLS":
                security = TransportSecurity.StartTlsRequired;
                break;
            case "PLAIN":
                warnings.Add(DiscoveryStepDetails.PlainSocketDropped);
                return null;
            default:
                warnings.Add(DiscoveryStepDetails.InvalidServerDropped);
                return null;
        }

        var hostname = raw.Hostname?.Trim().Replace("%EMAILDOMAIN%", emailDomain, StringComparison.Ordinal);
        if (!EmailAddressNormalizer.TryNormalizeHostName(hostname, out var host)
            || !int.TryParse(raw.Port?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < ServerEndpoint.MinPort or > ServerEndpoint.MaxPort)
        {
            warnings.Add(DiscoveryStepDetails.InvalidServerDropped);
            return null;
        }

        var auth = AutoconfigAuth.None;
        foreach (var value in raw.Authentication)
        {
            switch (value.Trim().ToLowerInvariant())
            {
                case "password-cleartext":
                case "plain":
                    auth |= AutoconfigAuth.Password;
                    break;
                case "oauth2":
                    auth |= AutoconfigAuth.OAuth2;
                    break;
                default:
                    // password-encrypted, NTLM, GSSAPI, client-IP-address, TLS-client-cert, none: unsupported in v1.
                    warnings.Add(DiscoveryStepDetails.UnsupportedAuthenticationDropped);
                    break;
            }
        }

        if (auth == AutoconfigAuth.None)
        {
            warnings.Add(DiscoveryStepDetails.InvalidServerDropped);
            return null;
        }

        var template = raw.UserName?.Trim();
        if (string.IsNullOrEmpty(template) || template.Length > MaxTemplateLength || template.Any(char.IsControl))
        {
            template = null;
        }

        return new AutoconfigServer(protocol, host, port, security, auth, template);
    }
}
