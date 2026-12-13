using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MailMonitor.Provider.Tests.FakeServers;

/// <summary>Behaviour switches of <see cref="FakePop3Server"/>.</summary>
internal sealed class FakePop3Options
{
    public bool SupportsCapa { get; set; } = true;

    public bool SupportsTop { get; set; } = true;

    public bool SupportsUidl { get; set; } = true;

    /// <summary>Advertise <c>SASL PLAIN</c> (otherwise only USER/PASS).</summary>
    public bool SaslPlain { get; set; }

    /// <summary>Advertise <c>EXPIRE 0</c>.</summary>
    public bool ExpireZero { get; set; }

    /// <summary>UIDLs whose DELE is answered with -ERR.</summary>
    public HashSet<string> DeleErrorUids { get; } = new(StringComparer.Ordinal);

    /// <summary>On QUIT: drop the connection without entering UPDATE (nothing deleted).</summary>
    public bool DropBeforeQuitCommit { get; set; }

    /// <summary>On QUIT: commit the deletions, then drop the connection without sending the response.</summary>
    public bool DropAfterQuitCommit { get; set; }

    /// <summary>After a QUIT that committed deletions, refuse every further connection (verification impossible).</summary>
    public bool RefuseConnectionsAfterCommit { get; set; }

    /// <summary>LIST sizes to announce instead of the real size (a server lying about the size), by UIDL.</summary>
    public Dictionary<string, long> AnnouncedSizes { get; } = new(StringComparer.Ordinal);

    /// <summary>UIDLs whose TOP is answered with the whole message (a server ignoring the line count, or a hostile one).</summary>
    public HashSet<string> TopSendsWholeMessageUids { get; } = new(StringComparer.Ordinal);

    /// <summary>Advertise <c>LOGIN-DELAY n</c> (RFC 2449 §6.8) after login; not enforced by the fake.</summary>
    public int? LoginDelaySeconds { get; set; }

    /// <summary>UIDLs whose TOP drops the connection instead of answering.</summary>
    public HashSet<string> DropOnTopUids { get; } = new(StringComparer.Ordinal);

    /// <summary>Answer QUIT with -ERR and do not delete anything (RFC 1939 allows "-ERR some deleted messages not removed").</summary>
    public bool QuitFails { get; set; }
}

/// <summary>
/// In-process POP3 server (RFC 1939 / RFC 2449 subset: CAPA, STLS, USER/PASS, AUTH PLAIN, STAT, LIST, UIDL, TOP, RETR,
/// DELE, RSET, NOOP, QUIT) with a mutable maildrop. Message numbers are fixed per session at login (RFC 1939 §5); DELE
/// only marks, QUIT from the TRANSACTION state commits (UPDATE), and a dropped session commits nothing.
/// </summary>
internal sealed class FakePop3Server : FakeServerBase
{
    private readonly Lock _gate = new();
    private readonly List<(string Uid, byte[] Raw)> _maildrop = [];
    private bool _committedOnce;

    public FakePop3Server(FakeTlsMode mode = FakeTlsMode.Implicit, FakePop3Options? options = null, X509Certificate2? certificate = null)
        : base(mode, certificate)
    {
        Options = options ?? new FakePop3Options();
    }

    public FakePop3Options Options { get; }

    public string UserName { get; set; } = "user@example.com";

    public string Password { get; set; } = "correct horse";

    /// <summary>Number of RETR commands received (for "never RETR during sync" assertions).</summary>
    public int RetrCount => Transcript.Count(c => c.Command.StartsWith("RETR", StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> Uids
    {
        get { lock (_gate) { return [.. _maildrop.Select(m => m.Uid)]; } }
    }

    public void Add(string uid, string rawMessage)
    {
        lock (_gate)
        {
            _maildrop.Add((uid, Encoding.UTF8.GetBytes(rawMessage.ReplaceLineEndings("\r\n"))));
        }
    }

    /// <summary>Another client deleted the message (message numbers of later sessions shift).</summary>
    public void RemoveExternally(string uid)
    {
        lock (_gate)
        {
            _maildrop.RemoveAll(m => m.Uid == uid);
        }
    }

    protected override async Task HandleConnectionAsync(Connection connection)
    {
        var ct = StopToken;
        if (Options.RefuseConnectionsAfterCommit && Volatile.Read(ref _committedOnce))
        {
            return;
        }

        await connection.WriteLineAsync("+OK Fake POP3 ready", ct).ConfigureAwait(false);
        string? user = null;
        List<(string Uid, byte[] Raw)>? session = null;
        var deleted = new HashSet<int>();

        while (true)
        {
            var line = await connection.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                return;
            }

            Record(line, connection.IsTls);
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var command = parts.Length > 0 ? parts[0].ToUpperInvariant() : string.Empty;
            var authenticated = session is not null;

            switch (command)
            {
                case "CAPA" when Options.SupportsCapa:
                    await connection.WriteLineAsync("+OK Capability list follows", ct).ConfigureAwait(false);
                    foreach (var capability in Capabilities(connection.IsTls, authenticated))
                    {
                        await connection.WriteLineAsync(capability, ct).ConfigureAwait(false);
                    }

                    await connection.WriteLineAsync(".", ct).ConfigureAwait(false);
                    break;

                case "STLS" when Mode == FakeTlsMode.StartTls && !connection.IsTls && !authenticated:
                    await connection.WriteLineAsync("+OK Begin TLS negotiation", ct).ConfigureAwait(false);
                    await connection.UpgradeToTlsAsync(ct).ConfigureAwait(false);
                    break;

                case "USER" when !authenticated && parts.Length == 2:
                    user = parts[1];
                    await connection.WriteLineAsync("+OK", ct).ConfigureAwait(false);
                    break;

                case "PASS" when !authenticated && user is not null:
                    if (user == UserName && line.Length > 5 && line[5..] == Password)
                    {
                        session = Snapshot();
                        await connection.WriteLineAsync("+OK Logged in", ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await connection.WriteLineAsync("-ERR [AUTH] Authentication failed", ct).ConfigureAwait(false);
                    }

                    break;

                case "AUTH" when !authenticated && parts.Length >= 2 && parts[1].Equals("PLAIN", StringComparison.OrdinalIgnoreCase):
                    var response = parts.Length >= 3 ? parts[2] : null;
                    if (response is null)
                    {
                        await connection.WriteLineAsync("+ ", ct).ConfigureAwait(false);
                        response = await connection.ReadLineAsync(ct).ConfigureAwait(false) ?? string.Empty;
                    }

                    if (CheckPlain(response))
                    {
                        session = Snapshot();
                        await connection.WriteLineAsync("+OK Logged in", ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await connection.WriteLineAsync("-ERR [AUTH] Authentication failed", ct).ConfigureAwait(false);
                    }

                    break;

                case "STAT" when session is not null:
                    var live = Live(session, deleted).ToList();
                    await connection.WriteLineAsync($"+OK {live.Count} {live.Sum(m => m.Message.Raw.Length)}", ct).ConfigureAwait(false);
                    break;

                case "LIST" when session is not null:
                    await ListAsync(connection, session, deleted, parts, (n, m) => (Options.AnnouncedSizes.TryGetValue(m.Uid, out var announced) ? announced : m.Raw.Length).ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                    break;

                case "UIDL" when session is not null && Options.SupportsUidl:
                    await ListAsync(connection, session, deleted, parts, (n, m) => m.Uid, ct).ConfigureAwait(false);
                    break;

                case "TOP" when session is not null && Options.SupportsTop && parts.Length == 3:
                    if (TryGet(session, deleted, parts[1], out var topMessage))
                    {
                        if (Options.DropOnTopUids.Contains(topMessage.Uid))
                        {
                            throw new DropConnectionException();
                        }

                        await connection.WriteLineAsync("+OK", ct).ConfigureAwait(false);
                        var top = Options.TopSendsWholeMessageUids.Contains(topMessage.Uid) ? topMessage.Raw : HeaderBlock(topMessage.Raw);
                        await WriteMultilineAsync(connection, top, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await connection.WriteLineAsync("-ERR no such message", ct).ConfigureAwait(false);
                    }

                    break;

                case "RETR" when session is not null && parts.Length == 2:
                    if (TryGet(session, deleted, parts[1], out var message))
                    {
                        await connection.WriteLineAsync($"+OK {message.Raw.Length} octets", ct).ConfigureAwait(false);
                        await WriteMultilineAsync(connection, message.Raw, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await connection.WriteLineAsync("-ERR no such message", ct).ConfigureAwait(false);
                    }

                    break;

                case "DELE" when session is not null && parts.Length == 2:
                    if (TryGet(session, deleted, parts[1], out var victim) && !Options.DeleErrorUids.Contains(victim.Uid))
                    {
                        deleted.Add(int.Parse(parts[1], CultureInfo.InvariantCulture));
                        await connection.WriteLineAsync("+OK marked", ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await connection.WriteLineAsync("-ERR cannot delete", ct).ConfigureAwait(false);
                    }

                    break;

                case "RSET" when session is not null:
                    deleted.Clear();
                    await connection.WriteLineAsync("+OK", ct).ConfigureAwait(false);
                    break;

                case "NOOP" when session is not null:
                    await connection.WriteLineAsync("+OK", ct).ConfigureAwait(false);
                    break;

                case "QUIT":
                    if (session is null)
                    {
                        await connection.WriteLineAsync("+OK bye", ct).ConfigureAwait(false);
                        return;
                    }

                    if (Options.DropBeforeQuitCommit)
                    {
                        throw new DropConnectionException();
                    }

                    if (Options.QuitFails)
                    {
                        await connection.WriteLineAsync("-ERR some deleted messages not removed", ct).ConfigureAwait(false);
                        return;
                    }

                    Commit(session, deleted);
                    if (Options.DropAfterQuitCommit)
                    {
                        throw new DropConnectionException();
                    }

                    await connection.WriteLineAsync("+OK bye", ct).ConfigureAwait(false);
                    return;

                default:
                    await connection.WriteLineAsync("-ERR unknown command", ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    private IEnumerable<string> Capabilities(bool tls, bool authenticated)
    {
        if (Mode == FakeTlsMode.StartTls && !tls && !authenticated)
        {
            yield return "STLS";
        }

        yield return "USER";
        if (Options.SaslPlain)
        {
            yield return "SASL PLAIN";
        }

        if (Options.SupportsTop)
        {
            yield return "TOP";
        }

        if (Options.SupportsUidl)
        {
            yield return "UIDL";
        }

        if (Options.ExpireZero)
        {
            yield return "EXPIRE 0";
        }

        if (authenticated && Options.LoginDelaySeconds is { } loginDelay)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"LOGIN-DELAY {loginDelay}");
        }

        yield return "RESP-CODES";
        yield return "AUTH-RESP-CODE";
    }

    private bool CheckPlain(string base64)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(base64)).Split('\0');
            return parts.Length == 3 && parts[1] == UserName && parts[2] == Password;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private List<(string Uid, byte[] Raw)> Snapshot()
    {
        lock (_gate)
        {
            return [.. _maildrop];
        }
    }

    private void Commit(List<(string Uid, byte[] Raw)> session, HashSet<int> deleted)
    {
        lock (_gate)
        {
            foreach (var number in deleted)
            {
                var uid = session[number - 1].Uid;
                _maildrop.RemoveAll(m => m.Uid == uid);
            }

            if (deleted.Count > 0)
            {
                _committedOnce = true;
            }
        }
    }

    private static IEnumerable<(int Number, (string Uid, byte[] Raw) Message)> Live(List<(string Uid, byte[] Raw)> session, HashSet<int> deleted) =>
        session.Select((m, i) => (i + 1, m)).Where(p => !deleted.Contains(p.Item1));

    private static bool TryGet(List<(string Uid, byte[] Raw)> session, HashSet<int> deleted, string argument, out (string Uid, byte[] Raw) message)
    {
        message = default;
        if (!int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1 || number > session.Count || deleted.Contains(number))
        {
            return false;
        }

        message = session[number - 1];
        return true;
    }

    private static async Task ListAsync(Connection connection, List<(string Uid, byte[] Raw)> session, HashSet<int> deleted, string[] parts, Func<int, (string Uid, byte[] Raw), string> value, CancellationToken ct)
    {
        if (parts.Length == 2)
        {
            if (TryGet(session, deleted, parts[1], out var single))
            {
                await connection.WriteLineAsync($"+OK {parts[1]} {value(int.Parse(parts[1], CultureInfo.InvariantCulture), single)}", ct).ConfigureAwait(false);
            }
            else
            {
                await connection.WriteLineAsync("-ERR no such message", ct).ConfigureAwait(false);
            }

            return;
        }

        await connection.WriteLineAsync("+OK", ct).ConfigureAwait(false);
        foreach (var (number, message) in Live(session, deleted))
        {
            await connection.WriteLineAsync($"{number} {value(number, message)}", ct).ConfigureAwait(false);
        }

        await connection.WriteLineAsync(".", ct).ConfigureAwait(false);
    }

    private static byte[] HeaderBlock(byte[] raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(end < 0 ? text : text[..(end + 4)]);
    }

    private static async Task WriteMultilineAsync(Connection connection, byte[] data, CancellationToken ct)
    {
        var text = Encoding.UTF8.GetString(data);
        if (!text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            text += "\r\n";
        }

        var builder = new StringBuilder();
        foreach (var line in text[..^2].Split("\r\n"))
        {
            builder.Append(line.StartsWith('.') ? "." + line : line).Append("\r\n");
        }

        builder.Append(".\r\n");
        await connection.WriteAsync(Encoding.UTF8.GetBytes(builder.ToString()), ct).ConfigureAwait(false);
    }
}
