using MailMonitor.Core.Messages;
using MailMonitor.Core.Providers;
using MailMonitor.Providers.MailKit.Internal;

namespace MailMonitor.Providers.MailKit.Imap;

/// <summary>
/// IMAP view of an operation: keys are parsed into <see cref="ImapMessageId"/> and grouped by folder and
/// UIDVALIDITY, because IMAP commands work on UID sets of one selected folder. Keys that cannot be parsed are
/// failed up front and never sent.
/// </summary>
internal sealed class ImapOperation : OperationTracker
{
    public const string FolderChanged = "FolderChanged";
    public const string NotInTrash = "NotInTrash";
    public const string TargetFolderMissing = "TargetFolderRequired";
    public const string AlreadyInTarget = "AlreadyInTarget";
    public const string NotCopied = "NotCopied";

    private readonly Dictionary<MessageKey, ImapMessageId> _ids = [];

    public ImapOperation(MessageOperationRequest request)
        : base(request)
    {
        foreach (var key in request.Messages.Distinct())
        {
            if (ImapMessageId.TryParse(key.ProviderMessageId, out var id) && ImapFolderRoles.IsUsableName(id.Value.FolderFullName))
            {
                _ids[key] = id.Value;
            }
        }
    }

    /// <summary>Pending keys grouped by (folder, UIDVALIDITY); unparsable pending keys are failed first.</summary>
    public IEnumerable<Group> PendingGroups()
    {
        Fail(PendingKeys.Where(k => !_ids.ContainsKey(k)).ToList(), InvalidKey, "The message identifier is not valid for this account.");
        var groups = PendingKeys
            .GroupBy(k => (_ids[k].FolderFullName, _ids[k].UidValidity))
            .Select(g => new Group(g.Key.FolderFullName, g.Key.UidValidity, [.. g.Select(k => (k, _ids[k].Uid))]))
            .ToList();
        return groups;
    }

    /// <summary>Messages of one folder with one UIDVALIDITY.</summary>
    public sealed class Group
    {
        private readonly List<(MessageKey Key, uint Uid)> _members;

        public Group(string folderFullName, uint uidValidity, List<(MessageKey Key, uint Uid)> members)
        {
            FolderFullName = folderFullName;
            UidValidity = uidValidity;
            _members = members;
        }

        public string FolderFullName { get; }

        public uint UidValidity { get; }

        public IReadOnlyList<uint> Uids => [.. _members.Select(m => m.Uid).Distinct()];

        public IReadOnlyList<MessageKey> Keys => [.. _members.Select(m => m.Key)];

        public IReadOnlyList<MessageKey> KeysFor(IEnumerable<uint> uids)
        {
            var set = uids.ToHashSet();
            return [.. _members.Where(m => set.Contains(m.Uid)).Select(m => m.Key)];
        }
    }
}
