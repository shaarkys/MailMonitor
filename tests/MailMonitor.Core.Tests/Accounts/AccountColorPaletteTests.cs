using MailMonitor.Core.Accounts;
using Xunit;

namespace MailMonitor.Core.Tests.Accounts;

public sealed class AccountColorPaletteTests
{
    [Fact]
    public void The_palette_has_distinct_normalized_colours()
    {
        Assert.Equal(10, AccountColorPalette.Colors.Count);
        Assert.Equal(AccountColorPalette.Colors.Count, AccountColorPalette.Colors.Distinct(StringComparer.Ordinal).Count());
        Assert.All(AccountColorPalette.Colors, c => Assert.Equal(c, AccountColorPalette.Normalize(c)));
    }

    [Theory]
    [InlineData("#2e7d32", "#2E7D32")]
    [InlineData("#ABCDEF", "#ABCDEF")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("red", null)]
    [InlineData("#FFF", null)]
    [InlineData("#FF00FF00", null)]
    [InlineData("#GG0000", null)]
    [InlineData(" #FF0000", null)]
    [InlineData("#FF0000 ", null)]
    [InlineData("#ＦF0000", null)] // full-width digit is not an ASCII hex digit
    public void Normalize_accepts_only_rrggbb(string? value, string? expected)
    {
        Assert.Equal(expected, AccountColorPalette.Normalize(value));
        Assert.Equal(expected is not null, AccountColorPalette.TryNormalize(value, out _));
    }

    [Fact]
    public void Next_colour_is_the_first_unused_palette_colour()
    {
        Assert.Equal("#2E7D32", AccountColorPalette.NextColor([]));
        Assert.Equal("#1565C0", AccountColorPalette.NextColor(["#2E7D32"]));
        Assert.Equal("#2E7D32", AccountColorPalette.NextColor(["#1565C0", "#c62828"]));
        // Unknown, invalid and missing colours do not occupy palette entries.
        Assert.Equal("#2E7D32", AccountColorPalette.NextColor([null, "#123456", "nonsense"]));
    }

    [Fact]
    public void Next_colour_cycles_when_the_palette_is_exhausted()
    {
        var used = new List<string?>();
        var handedOut = new List<string>();
        for (var i = 0; i < AccountColorPalette.Colors.Count * 2 + 1; i++)
        {
            var next = AccountColorPalette.NextColor(used);
            used.Add(next);
            handedOut.Add(next);
        }

        Assert.Equal(AccountColorPalette.Colors, handedOut.Take(10));
        Assert.Equal(AccountColorPalette.Colors, handedOut.Skip(10).Take(10));
        Assert.Equal(AccountColorPalette.Colors[0], handedOut[20]);
    }

    [Fact]
    public void Next_colour_prefers_the_least_used_colour()
    {
        var used = AccountColorPalette.Colors.Concat(AccountColorPalette.Colors.Take(3)).ToList<string?>();

        Assert.Equal(AccountColorPalette.Colors[3], AccountColorPalette.NextColor(used));
    }

    [Fact]
    public void Next_colour_rejects_null()
    {
        Assert.Throws<ArgumentNullException>(() => AccountColorPalette.NextColor(null!));
    }

    [Fact]
    public void Resolve_keeps_valid_colours_and_fills_the_rest_with_unused_colours()
    {
        var resolved = AccountColorPalette.Resolve(["#1565C0", null, "bad", "#abcdef", null]);

        Assert.Equal(["#1565C0", "#2E7D32", "#C62828", "#ABCDEF", "#6A1B9A"], resolved);
    }

    [Fact]
    public void Resolve_accounts_is_stable_and_follows_the_account_order()
    {
        var a = new AccountSettings { Id = AccountId.New(), DisplayName = "A", Protocol = MailProtocol.Mock, SortOrder = 2 };
        var b = new AccountSettings { Id = AccountId.New(), DisplayName = "B", Protocol = MailProtocol.Mock, SortOrder = 1, Color = "#2E7D32" };
        var c = new AccountSettings { Id = AccountId.New(), DisplayName = "C", Protocol = MailProtocol.Mock, SortOrder = 0 };

        var first = AccountColorPalette.ResolveAccounts([a, b, c]);
        var second = AccountColorPalette.ResolveAccounts([c, a, b]);

        Assert.Equal(first.OrderBy(p => p.Key.ToString()), second.OrderBy(p => p.Key.ToString()));
        Assert.Equal("#1565C0", first[c.Id]);
        Assert.Equal("#2E7D32", first[b.Id]);
        Assert.Equal("#C62828", first[a.Id]);
    }
}
