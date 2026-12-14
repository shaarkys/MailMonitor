using MailMonitor.Core.Accounts;
using MailMonitor.Infrastructure.Import;

namespace MailMonitor.Infrastructure.Tests.Import;

/// <summary>Colour handling of <see cref="ImportAccountBuilder"/>; the default colour itself is chosen when the import is applied.</summary>
public sealed class ImportAccountBuilderTests
{
    [Theory]
    [InlineData("#ff0000", "#FF0000")]
    [InlineData("#00838F", "#00838F")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("#F00", null)]
    [InlineData("rgb(255,0,0)", null)]
    [InlineData("#FF0000\u202E", null)]
    public void The_source_colour_is_kept_only_when_it_is_rrggbb(string? sourceColor, string? expected)
    {
        var builder = new ImportAccountBuilder(presets: null, oauthRegistry: null);

        var (draft, unsupported) = builder.Build(Source(sourceColor));

        Assert.Null(unsupported);
        Assert.NotNull(draft);
        Assert.Equal(expected, draft.Settings.Color);
        if (draft.Alternative is { } alternative)
        {
            Assert.Equal(expected, alternative.Color);
        }
    }

    private static ImportedServerAccount Source(string? color) => new()
    {
        ItemId = "Acc1",
        SourceName = "Personal",
        Protocol = MailProtocol.Imap,
        Host = "imap.example.com",
        Port = 993,
        Security = TransportSecurity.ImplicitTls,
        UserName = "user@example.com",
        EmailAddress = "user@example.com",
        Color = color,
    };
}
