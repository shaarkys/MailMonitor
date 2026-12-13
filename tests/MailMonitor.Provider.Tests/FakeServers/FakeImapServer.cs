using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using MimeKit;

namespace MailMonitor.Provider.Tests.FakeServers;

/// <summary>Capability and behaviour switches of <see cref="FakeImapServer"/>.</summary>
internal sealed class FakeImapOptions
{
    public bool Move { get; set; } = true;

    public bool UidPlus { get; set; } = true;

    public bool CondStore { get; set; }

    public bool QResync { get; set; }

    public bool Idle { get; set; } = true;

    public bool SpecialUse { get; set; } = true;

    /// <summary>Advertise <c>AUTH=PLAIN</c> (SASL); otherwise the client must use LOGIN.</summary>
    public bool SaslPlain { get; set; } = true;

    /// <summary>Advertise MOVE but answer <c>UID MOVE</c> with BAD (broken IMAP4rev2-style server).</summary>
    public bool RejectMoveWithBad { get; set; }

    /// <summary>Drop the connection when a command starting with this text arrives, before applying it.</summary>
    public string? DropBeforeCommand { get; set; }

    /// <summary>When true, <see cref="DropBeforeCommand"/> applies to one command only.</summary>
    public bool DropOnlyOnce { get; set; }

    /// <summary>Apply a command starting with this text, then drop the connection without responding.</summary>
    public string? DropAfterApplyingCommand { get; set; }

    /// <summary>During IDLE, never answer DONE (a connection that silently died): exercises the client's watchdog.</summary>
    public bool IgnoreIdleDone { get; set; }

    /// <summary>Answer <c>CAPABILITY</c> with BAD once TLS was negotiated through STARTTLS and before login.</summary>
    public bool RejectCapabilityAfterStartTls { get; set; }

    /// <summary>Text of the tagged NO response to a failed LOGIN/AUTHENTICATE.</summary>
    public string AuthenticationFailureText { get; set; } = "[AUTHENTICATIONFAILED] Invalid credentials";
}

/// <summary>A message stored by <see cref="FakeImapServer"/>.</summary>
internal sealed class FakeImapMessage
{
    public required uint Uid { get; set; }

    public required byte[] Raw { get; init; }

    public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DateTimeOffset InternalDate { get; init; }

    public ulong ModSeq { get; set; }
}

/// <summary>A mailbox of <see cref="FakeImapServer"/>.</summary>
internal sealed class FakeImapMailbox(string name, string? specialUse, uint uidValidity)
{
    public string Name { get; } = name;

    public string? SpecialUse { get; } = specialUse;

    public uint UidValidity { get; set; } = uidValidity;

    public uint UidNext { get; set; } = 1;

    public List<FakeImapMessage> Messages { get; } = [];

    /// <summary>Expunged UIDs with the mod-sequence of the expunge (for QRESYNC VANISHED (EARLIER)).</summary>
    public List<(uint Uid, ulong ModSeq)> Expunged { get; } = [];
}

/// <summary>
/// In-process IMAP4rev1 server implementing the subset MailKit uses in the provider tests: CAPABILITY, STARTTLS, LOGIN,
/// AUTHENTICATE PLAIN, ID, NAMESPACE, LIST/LSUB (with special-use attributes), SELECT/EXAMINE (UIDVALIDITY, UIDNEXT,
/// HIGHESTMODSEQ, QRESYNC), STATUS, ENABLE, UID SEARCH/FETCH/STORE/COPY/MOVE/EXPUNGE, EXPUNGE, CLOSE, UNSELECT,
/// IDLE/DONE, NOOP and LOGOUT. Every connection sees the same mailboxes; state changes are protected by one lock.
/// Fetching <c>BODY[...]</c> without <c>.PEEK</c> sets \Seen exactly like a real server, so tests can detect it.
/// </summary>
internal sealed class FakeImapServer : FakeServerBase
{
    private const char Delimiter = '/';
    private readonly Lock _gate = new();
    private readonly List<FakeImapMailbox> _mailboxes = [];
    private readonly List<SemaphoreSlim> _idleSignals = [];
    private ulong _modSeq = 1;

    public FakeImapServer(FakeTlsMode mode = FakeTlsMode.Implicit, FakeImapOptions? options = null, X509Certificate2? certificate = null)
        : base(mode, certificate)
    {
        Options = options ?? new FakeImapOptions();
        CreateMailbox("INBOX", null);
        CreateMailbox("Trash", "\\Trash");
        CreateMailbox("Junk", "\\Junk");
        CreateMailbox("Archive", "\\Archive");
        CreateMailbox("Sent", "\\Sent");
    }

    public FakeImapOptions Options { get; }

    public string UserName { get; set; } = "user@example.com";

    public string Password { get; set; } = "correct horse";

    /// <summary>Number of plain EXPUNGE or CLOSE commands received (must stay 0: never expunge unrelated messages).</summary>
    public int PlainExpungeCount { get; private set; }

    public FakeImapMailbox CreateMailbox(string name, string? specialUse, uint uidValidity = 1000)
    {
        lock (_gate)
        {
            var mailbox = new FakeImapMailbox(name, specialUse, uidValidity + (uint)_mailboxes.Count);
            _mailboxes.Add(mailbox);
            return mailbox;
        }
    }

    public FakeImapMailbox Mailbox(string name)
    {
        lock (_gate)
        {
            return _mailboxes.First(m => m.Name == name);
        }
    }

    public uint AddMessage(string mailbox, string raw, DateTimeOffset? internalDate = null, params string[] flags)
    {
        uint uid;
        lock (_gate)
        {
            var box = Find(mailbox) ?? throw new InvalidOperationException("No such mailbox.");
            var message = new FakeImapMessage
            {
                Uid = box.UidNext++,
                Raw = Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n")),
                InternalDate = internalDate ?? new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero).AddMinutes(box.UidNext),
                ModSeq = ++_modSeq,
            };
            foreach (var flag in flags)
            {
                message.Flags.Add(flag);
            }

            box.Messages.Add(message);
            uid = message.Uid;
        }

        SignalIdlers();
        return uid;
    }

    public IReadOnlyCollection<string> GetFlags(string mailbox, uint uid)
    {
        lock (_gate)
        {
            return [.. Find(mailbox)!.Messages.First(m => m.Uid == uid).Flags];
        }
    }

    public IReadOnlyList<uint> Uids(string mailbox)
    {
        lock (_gate)
        {
            return [.. Find(mailbox)!.Messages.Select(m => m.Uid)];
        }
    }

    /// <summary>Another client changed flags (bumps the mod-sequence; sessions in IDLE are told with FETCH FLAGS).</summary>
    public void SetFlags(string mailbox, uint uid, params string[] flags)
    {
        lock (_gate)
        {
            var message = Find(mailbox)!.Messages.First(m => m.Uid == uid);
            message.Flags.Clear();
            foreach (var flag in flags)
            {
                message.Flags.Add(flag);
            }

            message.ModSeq = ++_modSeq;
        }

        SignalIdlers();
    }

    /// <summary>Another client expunged a message.</summary>
    public void ExpungeExternally(string mailbox, uint uid)
    {
        lock (_gate)
        {
            var box = Find(mailbox)!;
            box.Messages.RemoveAll(m => m.Uid == uid);
            box.Expunged.Add((uid, ++_modSeq));
        }

        SignalIdlers();
    }

    /// <summary>The server re-created the mailbox: new UIDVALIDITY and renumbered UIDs.</summary>
    public void ResetUidValidity(string mailbox, uint newUidValidity)
    {
        lock (_gate)
        {
            var box = Find(mailbox)!;
            box.UidValidity = newUidValidity;
            box.UidNext = 1;
            box.Expunged.Clear();
            foreach (var message in box.Messages)
            {
                message.Uid = box.UidNext++;
            }
        }
    }

    protected override async Task HandleConnectionAsync(Connection connection)
    {
        var ct = StopToken;
        var state = new ConnectionState();
        var signal = new SemaphoreSlim(0);
        lock (_gate)
        {
            _idleSignals.Add(signal);
        }

        try
        {
            await connection.WriteLineAsync($"* OK [CAPABILITY {Capabilities(connection.IsTls, false)}] Fake IMAP ready", ct).ConfigureAwait(false);
            while (true)
            {
                var line = await ReadCommandAsync(connection, ct).ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }

                var space = line.IndexOf(' ', StringComparison.Ordinal);
                var tag = space > 0 ? line[..space] : line;
                var rest = space > 0 ? line[(space + 1)..] : string.Empty;
                Record(rest, connection.IsTls);
                if (Options.DropBeforeCommand is { } dropBefore && rest.StartsWith(dropBefore, StringComparison.OrdinalIgnoreCase))
                {
                    if (Options.DropOnlyOnce)
                    {
                        Options.DropBeforeCommand = null;
                    }

                    throw new DropConnectionException();
                }

                var tokens = ImapToken.Parse(rest);
                var command = tokens.Count > 0 ? tokens[0].ToString().ToUpperInvariant() : string.Empty;
                using var response = new ResponseBuilder();

                switch (command)
                {
                    case "STARTTLS" when Mode == FakeTlsMode.StartTls && !connection.IsTls:
                        await connection.WriteLineAsync($"{tag} OK Begin TLS negotiation now", ct).ConfigureAwait(false);
                        await connection.UpgradeToTlsAsync(ct).ConfigureAwait(false);
                        continue;

                    case "AUTHENTICATE":
                        await AuthenticateAsync(connection, state, tag, tokens, ct).ConfigureAwait(false);
                        continue;

                    case "IDLE" when state.Authenticated && Options.Idle:
                        await IdleAsync(connection, state, tag, signal, ct).ConfigureAwait(false);
                        continue;

                    case "LOGOUT":
                        await connection.WriteLineAsync("* BYE Logging out", ct).ConfigureAwait(false);
                        await connection.WriteLineAsync($"{tag} OK LOGOUT completed", ct).ConfigureAwait(false);
                        return;
                }

                lock (_gate)
                {
                    Dispatch(connection.IsTls, state, tag, command, tokens, response);
                }

                if (Options.DropAfterApplyingCommand is { } dropAfter && rest.StartsWith(dropAfter, StringComparison.OrdinalIgnoreCase))
                {
                    throw new DropConnectionException();
                }

                await connection.WriteAsync(response.ToArray(), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                _idleSignals.Remove(signal);
            }

            signal.Dispose();
        }
    }

    // ------------------------------------------------------------------ command dispatch (called under _gate)

    private void Dispatch(bool tls, ConnectionState state, string tag, string command, List<ImapToken> tokens, ResponseBuilder r)
    {
        var uid = false;
        if (command == "UID" && tokens.Count > 1)
        {
            uid = true;
            command = tokens[1].ToString().ToUpperInvariant();
            tokens = tokens[1..];
        }

        switch (command)
        {
            case "CAPABILITY" when Options.RejectCapabilityAfterStartTls && Mode == FakeTlsMode.StartTls && tls && !state.Authenticated:
                r.Line($"{tag} BAD CAPABILITY refused");
                return;

            case "CAPABILITY":
                r.Line($"* CAPABILITY {Capabilities(tls, state.Authenticated)}");
                r.Line($"{tag} OK CAPABILITY completed");
                return;

            case "NOOP":
            case "CHECK":
                ReportChanges(state, r);
                r.Line($"{tag} OK {command} completed");
                return;

            case "ID":
                r.Line("* ID NIL");
                r.Line($"{tag} OK ID completed");
                return;

            case "LOGIN":
                if (Mode == FakeTlsMode.StartTls && !tls)
                {
                    r.Line($"{tag} NO [PRIVACYREQUIRED] LOGIN is disabled before STARTTLS");
                    return;
                }

                if (tokens.Count == 3 && tokens[1].AsString() == UserName && tokens[2].AsString() == Password)
                {
                    state.Authenticated = true;
                    r.Line($"{tag} OK [CAPABILITY {Capabilities(tls, true)}] Logged in");
                }
                else
                {
                    r.Line($"{tag} NO {Options.AuthenticationFailureText}");
                }

                return;
        }

        if (!state.Authenticated)
        {
            r.Line($"{tag} BAD Not authenticated");
            return;
        }

        switch (command)
        {
            case "NAMESPACE":
                r.Line("* NAMESPACE ((\"\" \"/\")) NIL NIL");
                r.Line($"{tag} OK NAMESPACE completed");
                break;

            case "LIST":
            case "LSUB":
                List(command, tokens, r);
                r.Line($"{tag} OK {command} completed");
                break;

            case "ENABLE":
                var enabled = tokens.Skip(1).Select(t => t.ToString().ToUpperInvariant())
                    .Where(e => (e == "QRESYNC" && Options.QResync) || (e == "CONDSTORE" && Options.CondStore))
                    .ToList();
                if (enabled.Contains("QRESYNC"))
                {
                    state.QResync = true;
                }

                r.Line("* ENABLED" + string.Concat(enabled.Select(e => " " + e)));
                r.Line($"{tag} OK ENABLE completed");
                break;

            case "SELECT":
            case "EXAMINE":
                Select(state, tag, command == "EXAMINE", tokens, r);
                break;

            case "STATUS":
                Status(tag, tokens, r);
                break;

            case "UNSELECT":
                state.Selected = null;
                r.Line($"{tag} OK UNSELECT completed");
                break;

            case "CLOSE":
                if (state.Selected is { } closing && !state.ReadOnly)
                {
                    PlainExpungeCount++;
                    Expunge(state, closing, m => m.Flags.Contains("\\Deleted"), null);
                }

                state.Selected = null;
                r.Line($"{tag} OK CLOSE completed");
                break;

            case "SEARCH":
                Search(state, tag, uid, tokens, r);
                break;

            case "FETCH":
                Fetch(state, tag, uid, tokens, r);
                break;

            case "STORE":
                Store(state, tag, uid, tokens, r);
                break;

            case "COPY":
                Copy(state, tag, tokens, r, move: false);
                break;

            case "MOVE" when Options.Move:
                if (Options.RejectMoveWithBad)
                {
                    r.Line($"{tag} BAD Unknown command");
                    break;
                }

                Copy(state, tag, tokens, r, move: true);
                break;

            case "EXPUNGE":
                if (state.Selected is not { } box || state.ReadOnly)
                {
                    r.Line($"{tag} NO No mailbox selected for writing");
                    break;
                }

                if (uid)
                {
                    if (!Options.UidPlus)
                    {
                        r.Line($"{tag} BAD UID EXPUNGE not supported");
                        break;
                    }

                    var set = ParseSet(tokens[1].ToString(), box, true);
                    Expunge(state, box, m => m.Flags.Contains("\\Deleted") && set.Contains(m.Uid), r);
                }
                else
                {
                    PlainExpungeCount++;
                    Expunge(state, box, m => m.Flags.Contains("\\Deleted"), r);
                }

                r.Line($"{tag} OK EXPUNGE completed");
                break;

            default:
                r.Line($"{tag} BAD Unknown command");
                break;
        }
    }

    private string Capabilities(bool tls, bool authenticated)
    {
        var caps = new List<string> { "IMAP4rev1" };
        var plainPhase = Mode != FakeTlsMode.Implicit && !tls;
        if (Mode == FakeTlsMode.StartTls && !tls)
        {
            caps.Add("STARTTLS");
            caps.Add("LOGINDISABLED");
        }

        if (!authenticated && Options.SaslPlain && !(Mode == FakeTlsMode.StartTls && plainPhase))
        {
            caps.Add("AUTH=PLAIN");
            caps.Add("SASL-IR");
        }

        caps.AddRange(["ID", "NAMESPACE", "UNSELECT", "CHILDREN"]);
        if (Options.Idle)
        {
            caps.Add("IDLE");
        }

        if (Options.Move)
        {
            caps.Add("MOVE");
        }

        if (Options.UidPlus)
        {
            caps.Add("UIDPLUS");
        }

        if (Options.CondStore || Options.QResync)
        {
            caps.Add("CONDSTORE");
            caps.Add("ENABLE");
        }

        if (Options.QResync)
        {
            caps.Add("QRESYNC");
        }

        if (Options.SpecialUse)
        {
            caps.Add("SPECIAL-USE");
        }

        return string.Join(' ', caps);
    }

    private void List(string command, List<ImapToken> tokens, ResponseBuilder r)
    {
        // LIST [(selection)] reference pattern [RETURN (...)]
        var args = tokens.Skip(1).ToList();
        if (args.Count > 0 && args[0] is ImapToken.List)
        {
            args.RemoveAt(0);
        }

        if (args.Count < 2)
        {
            return;
        }

        var patterns = args[1] is ImapToken.List list ? list.Items.Select(i => i.AsString()).ToList() : [args[1].AsString()];
        foreach (var pattern in patterns)
        {
            if (pattern.Length == 0)
            {
                r.Line($"* {command} (\\Noselect) \"/\" \"\"");
                continue;
            }

            foreach (var mailbox in _mailboxes.Where(m => Matches(pattern, m.Name)))
            {
                var attributes = new List<string> { "\\HasNoChildren" };
                if (Options.SpecialUse && mailbox.SpecialUse is not null)
                {
                    attributes.Add(mailbox.SpecialUse);
                }

                r.Line($"* {command} ({string.Join(' ', attributes)}) \"/\" {ImapToken.Quote(mailbox.Name)}");
            }
        }
    }

    private static bool Matches(string pattern, string name)
    {
        if (pattern.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
        {
            return name.Equals("INBOX", StringComparison.OrdinalIgnoreCase);
        }

        var regex = "^" + string.Concat(pattern.Select(c => c switch
        {
            '*' => ".*",
            '%' => "[^/]*",
            _ => System.Text.RegularExpressions.Regex.Escape(c.ToString()),
        })) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(name, regex, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
    }

    private void Select(ConnectionState state, string tag, bool readOnly, List<ImapToken> tokens, ResponseBuilder r)
    {
        var box = tokens.Count > 1 ? Find(tokens[1].AsString()) : null;
        if (box is null)
        {
            state.Selected = null;
            r.Line($"{tag} NO [NONEXISTENT] Mailbox does not exist");
            return;
        }

        state.Selected = box;
        state.ReadOnly = readOnly;
        state.Remember(box);
        r.Line("* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)");
        r.Line($"* OK [PERMANENTFLAGS ({(readOnly ? string.Empty : "\\Answered \\Flagged \\Deleted \\Seen \\Draft \\*")})] Flags permitted");
        r.Line($"* {box.Messages.Count} EXISTS");
        r.Line("* 0 RECENT");
        r.Line($"* OK [UIDVALIDITY {box.UidValidity}] UIDs valid");
        r.Line($"* OK [UIDNEXT {box.UidNext}] Predicted next UID");
        if (Options.CondStore || Options.QResync)
        {
            r.Line($"* OK [HIGHESTMODSEQ {HighestModSeq(box)}] Highest");
        }

        // (QRESYNC (uidvalidity modseq [known-uids]))
        if (state.QResync && tokens.Count > 2 && tokens[2] is ImapToken.List { Items: [ImapToken.Atom { Value: var name }, ImapToken.List parameters] }
            && name.Equals("QRESYNC", StringComparison.OrdinalIgnoreCase) && parameters.Items.Count >= 2
            && uint.Parse(parameters.Items[0].ToString(), CultureInfo.InvariantCulture) == box.UidValidity)
        {
            var since = ulong.Parse(parameters.Items[1].ToString(), CultureInfo.InvariantCulture);
            var known = parameters.Items.Count > 2 ? ParseSet(parameters.Items[2].ToString(), box, true) : null;
            var vanished = box.Expunged.Where(e => e.ModSeq > since && (known is null || known.Contains(e.Uid))).Select(e => e.Uid).ToList();
            if (vanished.Count > 0)
            {
                r.Line($"* VANISHED (EARLIER) {FormatSet(vanished)}");
            }

            foreach (var (message, seq) in box.Messages.Select((m, i) => (m, i + 1)).Where(p => p.m.ModSeq > since))
            {
                r.Line($"* {seq} FETCH (UID {message.Uid} FLAGS ({string.Join(' ', message.Flags)}) MODSEQ ({message.ModSeq}))");
            }
        }

        r.Line($"{tag} OK [{(readOnly ? "READ-ONLY" : "READ-WRITE")}] {(readOnly ? "EXAMINE" : "SELECT")} completed");
    }

    private void Status(string tag, List<ImapToken> tokens, ResponseBuilder r)
    {
        var box = tokens.Count > 2 ? Find(tokens[1].AsString()) : null;
        if (box is null || tokens[2] is not ImapToken.List items)
        {
            r.Line($"{tag} NO [NONEXISTENT] Mailbox does not exist");
            return;
        }

        var values = new List<string>();
        foreach (var item in items.Items.Select(i => i.ToString().ToUpperInvariant()))
        {
            var value = item switch
            {
                "MESSAGES" => box.Messages.Count.ToString(CultureInfo.InvariantCulture),
                "UIDNEXT" => box.UidNext.ToString(CultureInfo.InvariantCulture),
                "UIDVALIDITY" => box.UidValidity.ToString(CultureInfo.InvariantCulture),
                "UNSEEN" => box.Messages.Count(m => !m.Flags.Contains("\\Seen")).ToString(CultureInfo.InvariantCulture),
                "RECENT" => "0",
                "HIGHESTMODSEQ" => HighestModSeq(box).ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
            if (value is not null)
            {
                values.Add(item + " " + value);
            }
        }

        r.Line($"* STATUS {ImapToken.Quote(box.Name)} ({string.Join(' ', values)})");
        r.Line($"{tag} OK STATUS completed");
    }

    private static void Search(ConnectionState state, string tag, bool uid, List<ImapToken> tokens, ResponseBuilder r)
    {
        if (state.Selected is not { } box)
        {
            r.Line($"{tag} NO No mailbox selected");
            return;
        }

        IEnumerable<(FakeImapMessage Message, int Seq)> matches = box.Messages.Select((m, i) => (m, i + 1));
        for (var i = 1; i < tokens.Count; i++)
        {
            var key = tokens[i].ToString().ToUpperInvariant();
            switch (key)
            {
                case "ALL":
                    break;
                case "DELETED":
                    matches = matches.Where(p => p.Message.Flags.Contains("\\Deleted"));
                    break;
                case "UID" when i + 1 < tokens.Count:
                    var set = ParseSet(tokens[++i].ToString(), box, true);
                    matches = matches.Where(p => set.Contains(p.Message.Uid));
                    break;
                case "RETURN":
                    i = tokens.Count;
                    break;
                default:
                    if (char.IsDigit(key[0]) || key[0] == '*')
                    {
                        var seqs = ParseSet(key, box, false);
                        matches = matches.Where(p => seqs.Contains((uint)p.Seq));
                    }

                    break;
            }
        }

        var result = matches.Select(p => uid ? p.Message.Uid : (uint)p.Seq).ToList();
        r.Line("* SEARCH" + string.Concat(result.Select(n => " " + n.ToString(CultureInfo.InvariantCulture))));
        r.Line($"{tag} OK SEARCH completed");
    }

    private void Fetch(ConnectionState state, string tag, bool uid, List<ImapToken> tokens, ResponseBuilder r)
    {
        if (state.Selected is not { } box || tokens.Count < 3)
        {
            r.Line($"{tag} NO No mailbox selected");
            return;
        }

        var set = ParseSet(tokens[1].ToString(), box, uid);
        var items = tokens[2] is ImapToken.List list ? [.. list.Items.Select(i => i.ToString())] : new List<string> { tokens[2].ToString() };
        ulong? changedSince = null;
        if (tokens.Count > 3 && tokens[3] is ImapToken.List modifiers)
        {
            for (var i = 0; i + 1 < modifiers.Items.Count; i++)
            {
                if (modifiers.Items[i].ToString().Equals("CHANGEDSINCE", StringComparison.OrdinalIgnoreCase))
                {
                    changedSince = ulong.Parse(modifiers.Items[i + 1].ToString(), CultureInfo.InvariantCulture);
                }
            }
        }

        var expanded = items.SelectMany(i => i.ToUpperInvariant() switch
        {
            "ALL" => ["FLAGS", "INTERNALDATE", "RFC822.SIZE", "ENVELOPE"],
            "FAST" => ["FLAGS", "INTERNALDATE", "RFC822.SIZE"],
            "FULL" => new[] { "FLAGS", "INTERNALDATE", "RFC822.SIZE", "ENVELOPE", "BODY" },
            _ => [i],
        }).ToList();
        if (uid && !expanded.Any(i => i.Equals("UID", StringComparison.OrdinalIgnoreCase)))
        {
            expanded.Insert(0, "UID");
        }

        if (changedSince is not null && !expanded.Any(i => i.Equals("MODSEQ", StringComparison.OrdinalIgnoreCase)))
        {
            expanded.Add("MODSEQ");
        }

        for (var index = 0; index < box.Messages.Count; index++)
        {
            var message = box.Messages[index];
            var seq = index + 1;
            if (!set.Contains(uid ? message.Uid : (uint)seq) || (changedSince is { } since && message.ModSeq <= since))
            {
                continue;
            }

            r.Append($"* {seq} FETCH (");
            var first = true;
            foreach (var item in expanded)
            {
                if (!first)
                {
                    r.Append(" ");
                }

                first = false;
                AppendFetchItem(state, message, item, r);
            }

            r.Line(")");
        }

        r.Line($"{tag} OK FETCH completed");
    }

    private void AppendFetchItem(ConnectionState state, FakeImapMessage message, string item, ResponseBuilder r)
    {
        var upper = item.ToUpperInvariant();
        switch (upper)
        {
            case "UID":
                r.Append($"UID {message.Uid}");
                return;
            case "FLAGS":
                r.Append($"FLAGS ({string.Join(' ', message.Flags)})");
                return;
            case "INTERNALDATE":
                r.Append("INTERNALDATE \"" + message.InternalDate.ToUniversalTime().ToString("dd-MMM-yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " +0000\"");
                return;
            case "RFC822.SIZE":
                r.Append($"RFC822.SIZE {message.Raw.Length}");
                return;
            case "MODSEQ":
                r.Append($"MODSEQ ({message.ModSeq})");
                return;
            case "ENVELOPE":
                r.Append("ENVELOPE ");
                AppendEnvelope(Parse(message), r);
                return;
            case "BODYSTRUCTURE":
            case "BODY":
                r.Append(upper + " ");
                AppendBodyStructure(Parse(message).Body ?? new TextPart("plain"), r);
                return;
            case "RFC822.HEADER":
                r.Append("RFC822.HEADER ");
                r.Literal(HeaderBlock(message.Raw));
                return;
        }

        if (upper.StartsWith("BODY", StringComparison.Ordinal))
        {
            var peek = upper.StartsWith("BODY.PEEK[", StringComparison.Ordinal);
            var open = item.IndexOf('[', StringComparison.Ordinal);
            var close = item.LastIndexOf(']');
            var section = item[(open + 1)..close];
            var partial = item[(close + 1)..];
            var data = SectionData(message.Raw, section);
            var name = "BODY[" + section + "]";
            if (partial.StartsWith('<'))
            {
                var range = partial.Trim('<', '>').Split('.');
                var offset = int.Parse(range[0], CultureInfo.InvariantCulture);
                var length = range.Length > 1 ? int.Parse(range[1], CultureInfo.InvariantCulture) : data.Length;
                data = data.Skip(offset).Take(length).ToArray();
                name += $"<{offset}>";
            }

            if (!peek && !state.ReadOnly)
            {
                // A real server sets \Seen on BODY[...] without .PEEK.
                message.Flags.Add("\\Seen");
                message.ModSeq = ++_modSeq;
            }

            r.Append(name + " ");
            r.Literal(data);
            return;
        }

        throw new InvalidOperationException("Unsupported FETCH item in the fake server: " + item);
    }

    private static byte[] SectionData(byte[] raw, string section)
    {
        var upper = section.ToUpperInvariant();
        if (upper.Length == 0)
        {
            return raw;
        }

        var header = HeaderBlock(raw);
        if (upper == "HEADER")
        {
            return header;
        }

        if (upper == "TEXT")
        {
            return raw[header.Length..];
        }

        if (upper.StartsWith("HEADER.FIELDS", StringComparison.Ordinal))
        {
            var not = upper.StartsWith("HEADER.FIELDS.NOT", StringComparison.Ordinal);
            var names = section[(section.IndexOf('(', StringComparison.Ordinal) + 1)..section.LastIndexOf(')')]
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(n => n.Trim('"'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var builder = new StringBuilder();
            foreach (var field in UnfoldedFields(header))
            {
                var colon = field.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0 && names.Contains(field[..colon].Trim()) != not)
                {
                    builder.Append(field).Append("\r\n");
                }
            }

            builder.Append("\r\n");
            return Encoding.UTF8.GetBytes(builder.ToString());
        }

        throw new InvalidOperationException("Unsupported body section in the fake server: " + section);
    }

    private static IEnumerable<string> UnfoldedFields(byte[] header)
    {
        var lines = Encoding.UTF8.GetString(header).Split("\r\n");
        var current = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                current.Append("\r\n").Append(line);
                continue;
            }

            if (current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }

            current.Append(line);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    private static byte[] HeaderBlock(byte[] raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(end < 0 ? text + "\r\n" : text[..(end + 4)]);
    }

    private void Store(ConnectionState state, string tag, bool uid, List<ImapToken> tokens, ResponseBuilder r)
    {
        if (state.Selected is not { } box || tokens.Count < 4)
        {
            r.Line($"{tag} NO No mailbox selected");
            return;
        }

        if (state.ReadOnly)
        {
            r.Line($"{tag} NO [READ-ONLY] Mailbox is read-only");
            return;
        }

        var set = ParseSet(tokens[1].ToString(), box, uid);
        var position = 2;
        if (tokens[position] is ImapToken.List)
        {
            position++; // (UNCHANGEDSINCE n): every message is unchanged in these tests.
        }

        var action = tokens[position].ToString().ToUpperInvariant();
        var flags = tokens[position + 1] is ImapToken.List list ? list.Items.Select(i => i.ToString()).ToList() : [tokens[position + 1].ToString()];
        var silent = action.EndsWith(".SILENT", StringComparison.Ordinal);
        for (var index = 0; index < box.Messages.Count; index++)
        {
            var message = box.Messages[index];
            if (!set.Contains(uid ? message.Uid : (uint)(index + 1)))
            {
                continue;
            }

            if (action.StartsWith('+'))
            {
                message.Flags.UnionWith(flags);
            }
            else if (action.StartsWith('-'))
            {
                message.Flags.ExceptWith(flags);
            }
            else
            {
                message.Flags.Clear();
                message.Flags.UnionWith(flags);
            }

            message.ModSeq = ++_modSeq;
            if (!silent)
            {
                r.Line($"* {index + 1} FETCH (UID {message.Uid} FLAGS ({string.Join(' ', message.Flags)}))");
            }
        }

        r.Line($"{tag} OK STORE completed");
    }

    private void Copy(ConnectionState state, string tag, List<ImapToken> tokens, ResponseBuilder r, bool move)
    {
        if (state.Selected is not { } box || tokens.Count < 3)
        {
            r.Line($"{tag} NO No mailbox selected");
            return;
        }

        if (move && state.ReadOnly)
        {
            r.Line($"{tag} NO [READ-ONLY] Mailbox is read-only");
            return;
        }

        var target = Find(tokens[2].AsString());
        if (target is null)
        {
            r.Line($"{tag} NO [TRYCREATE] Mailbox does not exist");
            return;
        }

        var set = ParseSet(tokens[1].ToString(), box, true);
        var sources = new List<uint>();
        var destinations = new List<uint>();
        foreach (var message in box.Messages.Where(m => set.Contains(m.Uid)).ToList())
        {
            var copy = new FakeImapMessage { Uid = target.UidNext++, Raw = message.Raw, InternalDate = message.InternalDate, ModSeq = ++_modSeq };
            copy.Flags.UnionWith(message.Flags.Where(f => !f.Equals("\\Deleted", StringComparison.OrdinalIgnoreCase)));
            target.Messages.Add(copy);
            sources.Add(message.Uid);
            destinations.Add(copy.Uid);
        }

        var copyUid = Options.UidPlus && sources.Count > 0
            ? $"[COPYUID {target.UidValidity} {FormatSet(sources)} {FormatSet(destinations)}] "
            : string.Empty;
        if (move)
        {
            if (copyUid.Length > 0)
            {
                r.Line($"* OK {copyUid}Moved");
            }

            Expunge(state, box, m => sources.Contains(m.Uid), r);
            r.Line($"{tag} OK MOVE completed");
        }
        else
        {
            r.Line($"{tag} OK {copyUid}COPY completed");
        }
    }

    private void Expunge(ConnectionState state, FakeImapMailbox box, Func<FakeImapMessage, bool> predicate, ResponseBuilder? r)
    {
        var removed = new List<uint>();
        for (var index = box.Messages.Count - 1; index >= 0; index--)
        {
            var message = box.Messages[index];
            if (!predicate(message))
            {
                continue;
            }

            box.Messages.RemoveAt(index);
            box.Expunged.Add((message.Uid, ++_modSeq));
            removed.Add(message.Uid);
            if (r is not null && !state.QResync)
            {
                r.Line($"* {index + 1} EXPUNGE");
            }
        }

        if (r is not null && state.QResync && removed.Count > 0)
        {
            r.Line($"* VANISHED {FormatSet(removed)}");
        }

        if (ReferenceEquals(state.Selected, box))
        {
            state.Remember(box);
        }
    }

    /// <summary>
    /// Tells a session what other sessions changed since it last heard (RFC 3501 §7.3.1, §7.4): expunged messages as
    /// <c>EXPUNGE</c> (or <c>VANISHED</c> under QRESYNC), changed flags as <c>FETCH (FLAGS ...)</c>, new messages as a
    /// growing <c>EXISTS</c>. EXISTS therefore never shrinks.
    /// </summary>
    private static void ReportChanges(ConnectionState state, ResponseBuilder r)
    {
        if (state.Selected is not { } box)
        {
            return;
        }

        var present = box.Messages.ToDictionary(m => m.Uid);
        var vanished = new List<uint>();
        for (var index = state.KnownUids.Count - 1; index >= 0; index--)
        {
            var uid = state.KnownUids[index];
            if (present.ContainsKey(uid))
            {
                continue;
            }

            state.KnownUids.RemoveAt(index);
            state.KnownFlags.Remove(uid);
            if (state.QResync)
            {
                vanished.Add(uid);
            }
            else
            {
                r.Line($"* {index + 1} EXPUNGE");
            }
        }

        if (vanished.Count > 0)
        {
            r.Line($"* VANISHED {FormatSet(vanished)}");
        }

        for (var index = 0; index < state.KnownUids.Count; index++)
        {
            var message = present[state.KnownUids[index]];
            var flags = string.Join(' ', message.Flags.Order(StringComparer.OrdinalIgnoreCase));
            if (state.KnownFlags.TryGetValue(message.Uid, out var known) && known == flags)
            {
                continue;
            }

            state.KnownFlags[message.Uid] = flags;
            r.Line($"* {index + 1} FETCH (UID {message.Uid} FLAGS ({flags}))");
        }

        var added = box.Messages.Where(m => !state.KnownFlags.ContainsKey(m.Uid) && !state.KnownUids.Contains(m.Uid)).ToList();
        if (added.Count > 0)
        {
            foreach (var message in added)
            {
                state.KnownUids.Add(message.Uid);
                state.KnownFlags[message.Uid] = string.Join(' ', message.Flags.Order(StringComparer.OrdinalIgnoreCase));
            }

            r.Line($"* {state.KnownUids.Count} EXISTS");
        }
    }

    private static ulong HighestModSeq(FakeImapMailbox box) =>
        Math.Max(box.Messages.Select(m => m.ModSeq).DefaultIfEmpty(1UL).Max(), box.Expunged.Select(e => e.ModSeq).DefaultIfEmpty(1UL).Max());

    private FakeImapMailbox? Find(string name) =>
        _mailboxes.FirstOrDefault(m => name.Equals("INBOX", StringComparison.OrdinalIgnoreCase)
            ? m.Name.Equals("INBOX", StringComparison.OrdinalIgnoreCase)
            : m.Name == name);

    private static HashSet<uint> ParseSet(string set, FakeImapMailbox box, bool uid)
    {
        var max = uid ? box.Messages.Select(m => m.Uid).DefaultIfEmpty(0u).Max() : (uint)box.Messages.Count;
        var result = new HashSet<uint>();
        foreach (var part in set.Split(','))
        {
            var bounds = part.Split(':');
            var a = bounds[0] == "*" ? max : uint.Parse(bounds[0], CultureInfo.InvariantCulture);
            var b = bounds.Length == 1 ? a : bounds[1] == "*" ? max : uint.Parse(bounds[1], CultureInfo.InvariantCulture);
            var (low, high) = a <= b ? (a, b) : (b, a);
            if (uid)
            {
                foreach (var message in box.Messages.Where(m => m.Uid >= low && m.Uid <= high))
                {
                    result.Add(message.Uid);
                }

                // Known UIDs in QRESYNC parameters may refer to expunged messages.
                foreach (var expunged in box.Expunged.Where(e => e.Uid >= low && e.Uid <= high))
                {
                    result.Add(expunged.Uid);
                }
            }
            else
            {
                for (var n = low; n <= high && n != 0; n++)
                {
                    result.Add(n);
                }
            }
        }

        return result;
    }

    private static string FormatSet(IEnumerable<uint> values) => string.Join(',', values.Select(v => v.ToString(CultureInfo.InvariantCulture)));

    // ------------------------------------------------------------------ envelope and body structure

    private static MimeMessage Parse(FakeImapMessage message)
    {
        // Header limits like a lenient real server, so tests can deliver headers larger than the client's own limit.
        using var stream = new MemoryStream(message.Raw);
        return MimeMessage.Load(new ParserOptions { MaxHeaderLength = int.MaxValue / 2 }, stream);
    }

    private static void AppendEnvelope(MimeMessage message, ResponseBuilder r)
    {
        r.Append("(");
        r.String(message.Headers[HeaderId.Date]);
        r.Append(" ");
        r.String(RawHeader(message, HeaderId.Subject));
        foreach (var list in new[] { message.From, message.Sender is null ? message.From : new InternetAddressList([message.Sender]), message.ReplyTo.Count > 0 ? message.ReplyTo : message.From, message.To, message.Cc, message.Bcc })
        {
            r.Append(" ");
            AppendAddresses(list, r);
        }

        r.Append(" ");
        r.String(message.Headers[HeaderId.InReplyTo]);
        r.Append(" ");
        r.String(message.Headers[HeaderId.MessageId]);
        r.Append(")");
    }

    private static string? RawHeader(MimeMessage message, HeaderId id)
    {
        var header = message.Headers.FirstOrDefault(h => h.Id == id);
        return header is null ? null : Encoding.UTF8.GetString(header.RawValue).Replace("\r\n", string.Empty, StringComparison.Ordinal).Trim();
    }

    private static void AppendAddresses(InternetAddressList list, ResponseBuilder r)
    {
        var mailboxes = list.Mailboxes.ToList();
        if (mailboxes.Count == 0)
        {
            r.Append("NIL");
            return;
        }

        r.Append("(");
        foreach (var mailbox in mailboxes)
        {
            var at = mailbox.Address.LastIndexOf('@');
            r.Append("(");
            r.String(string.IsNullOrEmpty(mailbox.Name) ? null : mailbox.Name);
            r.Append(" NIL ");
            r.String(at < 0 ? mailbox.Address : mailbox.Address[..at]);
            r.Append(" ");
            r.String(at < 0 ? null : mailbox.Address[(at + 1)..]);
            r.Append(")");
        }

        r.Append(")");
    }

    private static void AppendBodyStructure(MimeEntity entity, ResponseBuilder r)
    {
        if (entity is Multipart multipart)
        {
            r.Append("(");
            foreach (var child in multipart)
            {
                AppendBodyStructure(child, r);
            }

            r.Append(" ");
            r.String(multipart.ContentType.MediaSubtype.ToUpperInvariant());
            r.Append(")");
            return;
        }

        var part = (MimePart)entity;
        var type = part.ContentType;
        r.Append("(");
        r.String(type.MediaType.ToUpperInvariant());
        r.Append(" ");
        r.String(type.MediaSubtype.ToUpperInvariant());
        r.Append(" ");
        if (type.Parameters.Count == 0)
        {
            r.Append("NIL");
        }
        else
        {
            r.Append("(");
            r.Append(string.Join(' ', type.Parameters.Select(p => ImapToken.Quote(p.Name.ToUpperInvariant()) + " " + ImapToken.Quote(p.Value))));
            r.Append(")");
        }

        long size;
        using (var content = new MemoryStream())
        {
            part.Content?.WriteTo(content);
            size = content.Length;
        }

        var encoding = part.ContentTransferEncoding switch
        {
            ContentEncoding.Base64 => "BASE64",
            ContentEncoding.QuotedPrintable => "QUOTED-PRINTABLE",
            ContentEncoding.EightBit => "8BIT",
            _ => "7BIT",
        };
        r.Append($" NIL NIL \"{encoding}\" {size}");
        if (type.IsMimeType("text", "*"))
        {
            r.Append(" 1");
        }

        // Extension data: md5, disposition, language, location.
        r.Append(" NIL ");
        if (part.ContentDisposition is { } disposition)
        {
            r.Append("(");
            r.String(disposition.Disposition.ToUpperInvariant());
            r.Append(" ");
            r.Append(disposition.Parameters.Count == 0
                ? "NIL"
                : "(" + string.Join(' ', disposition.Parameters.Select(p => ImapToken.Quote(p.Name.ToUpperInvariant()) + " " + ImapToken.Quote(p.Value))) + ")");
            r.Append(")");
        }
        else
        {
            r.Append("NIL");
        }

        r.Append(" NIL NIL)");
    }

    // ------------------------------------------------------------------ IDLE, AUTHENTICATE and command reading

    private async Task IdleAsync(Connection connection, ConnectionState state, string tag, SemaphoreSlim signal, CancellationToken ct)
    {
        await connection.WriteLineAsync("+ idling", ct).ConfigureAwait(false);
        var read = connection.ReadLineAsync(ct);
        while (true)
        {
            using var wakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var wake = signal.WaitAsync(wakeCancellation.Token);
            var first = await Task.WhenAny(read, wake).ConfigureAwait(false);
            if (first == read)
            {
                // Do not leave an orphaned waiter that would swallow a later signal.
                await wakeCancellation.CancelAsync().ConfigureAwait(false);
                var line = await read.ConfigureAwait(false);
                if (line is null)
                {
                    throw new DropConnectionException();
                }

                Record(line, connection.IsTls);
                if (!line.Trim().Equals("DONE", StringComparison.OrdinalIgnoreCase))
                {
                    // Anything but DONE during IDLE is a protocol violation (RFC 2177).
                    await connection.WriteLineAsync($"{tag} BAD Expected DONE", ct).ConfigureAwait(false);
                    return;
                }

                if (Options.IgnoreIdleDone)
                {
                    // A connection that died silently: keep reading, never answer.
                    read = connection.ReadLineAsync(ct);
                    continue;
                }

                await connection.WriteLineAsync($"{tag} OK IDLE terminated", ct).ConfigureAwait(false);
                return;
            }

            using var response = new ResponseBuilder();
            lock (_gate)
            {
                ReportChanges(state, response);
            }

            await connection.WriteAsync(response.ToArray(), ct).ConfigureAwait(false);
        }
    }

    private async Task AuthenticateAsync(Connection connection, ConnectionState state, string tag, List<ImapToken> tokens, CancellationToken ct)
    {
        if (tokens.Count < 2 || !tokens[1].ToString().Equals("PLAIN", StringComparison.OrdinalIgnoreCase) || !Options.SaslPlain)
        {
            await connection.WriteLineAsync($"{tag} NO Unsupported mechanism", ct).ConfigureAwait(false);
            return;
        }

        var response = tokens.Count > 2 ? tokens[2].ToString() : null;
        if (response is null)
        {
            await connection.WriteLineAsync("+ ", ct).ConfigureAwait(false);
            response = await connection.ReadLineAsync(ct).ConfigureAwait(false) ?? string.Empty;
        }

        var ok = false;
        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(response)).Split('\0');
            ok = parts.Length == 3 && parts[1] == UserName && parts[2] == Password;
        }
        catch (FormatException)
        {
        }

        if (ok)
        {
            state.Authenticated = true;
            await connection.WriteLineAsync($"{tag} OK [CAPABILITY {Capabilities(connection.IsTls, true)}] Logged in", ct).ConfigureAwait(false);
        }
        else
        {
            await connection.WriteLineAsync($"{tag} NO {Options.AuthenticationFailureText}", ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads a command line and inlines synchronizing literals (<c>{n}</c>) as quoted strings.</summary>
    private static async Task<string?> ReadCommandAsync(Connection connection, CancellationToken ct)
    {
        var line = await connection.ReadLineAsync(ct).ConfigureAwait(false);
        if (line is null)
        {
            return null;
        }

        var builder = new StringBuilder();
        while (true)
        {
            var match = System.Text.RegularExpressions.Regex.Match(line, @"\{(\d+)(\+?)\}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
            if (!match.Success)
            {
                builder.Append(line);
                return builder.ToString();
            }

            builder.Append(line[..match.Index]);
            if (match.Groups[2].Value.Length == 0)
            {
                await connection.WriteLineAsync("+ Ready for literal data", ct).ConfigureAwait(false);
            }

            var data = await connection.ReadExactlyAsync(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            builder.Append(ImapToken.Quote(Encoding.UTF8.GetString(data)));
            line = await connection.ReadLineAsync(ct).ConfigureAwait(false) ?? string.Empty;
        }
    }

    private void SignalIdlers()
    {
        lock (_gate)
        {
            foreach (var signal in _idleSignals)
            {
                signal.Release();
            }
        }
    }

    private sealed class ConnectionState
    {
        public bool Authenticated { get; set; }

        public FakeImapMailbox? Selected { get; set; }

        public bool ReadOnly { get; set; }

        public bool QResync { get; set; }

        /// <summary>UIDs in message-sequence order as this session knows them.</summary>
        public List<uint> KnownUids { get; } = [];

        /// <summary>Flags of each known UID as last reported to this session.</summary>
        public Dictionary<uint, string> KnownFlags { get; } = [];

        public void Remember(FakeImapMailbox box)
        {
            KnownUids.Clear();
            KnownFlags.Clear();
            foreach (var message in box.Messages)
            {
                KnownUids.Add(message.Uid);
                KnownFlags[message.Uid] = string.Join(' ', message.Flags.Order(StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    /// <summary>Builds a response with IMAP literals.</summary>
    private sealed class ResponseBuilder : IDisposable
    {
        private readonly MemoryStream _buffer = new();

        public void Dispose() => _buffer.Dispose();

        public void Append(string text) => _buffer.Write(Encoding.UTF8.GetBytes(text));

        public void Line(string text) => Append(text + "\r\n");

        public void Literal(byte[] data)
        {
            Append("{" + data.Length.ToString(CultureInfo.InvariantCulture) + "}\r\n");
            _buffer.Write(data);
        }

        /// <summary>NIL, a quoted string, or a literal for text that cannot be quoted (non-ASCII, CR/LF).</summary>
        public void String(string? value)
        {
            if (value is null)
            {
                Append("NIL");
            }
            else if (value.Any(c => c > 0x7E || c < 0x20))
            {
                Literal(Encoding.UTF8.GetBytes(value));
            }
            else
            {
                Append(ImapToken.Quote(value));
            }
        }

        public byte[] ToArray() => _buffer.ToArray();
    }
}
