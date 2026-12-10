namespace MailMonitor.Core.Accounts;

/// <summary>
/// Stable, locally generated identity of a configured account. Never derived from the e-mail
/// address, so renaming or re-authenticating an account keeps its cached state and rules.
/// </summary>
public readonly record struct AccountId(Guid Value)
{
    public static AccountId New() => new(Guid.NewGuid());

    public static AccountId Parse(string value) => new(Guid.ParseExact(value, "N"));

    public static bool TryParse(string? value, out AccountId id)
    {
        if (Guid.TryParseExact(value, "N", out var guid) && guid != Guid.Empty)
        {
            id = new AccountId(guid);
            return true;
        }

        id = default;
        return false;
    }

    public bool IsEmpty => Value == Guid.Empty;

    public override string ToString() => Value.ToString("N");
}
