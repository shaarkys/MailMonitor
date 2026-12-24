using MailMonitor.Application.Configuration;
using MailMonitor.Core.Configuration;
using MailMonitor.Core.Rules;

namespace MailMonitor.Desktop.Services;

/// <summary>
/// Load-modify-save of the desktop-owned parts of the configuration (general settings, UI
/// preferences and the rule list edited in the rules window). Every update re-reads the file first and only replaces the sections it owns. The
/// whole sequence holds the process-wide <see cref="ConfigurationWriteGate"/> that the account
/// service also uses, so an account change and a settings save can never overwrite each other.
/// </summary>
internal sealed class ConfigurationUpdater : IDisposable
{
    private readonly IConfigurationStore _store;
    private readonly ConfigurationWriteGate _gate;
    private readonly bool _ownsGate;

    /// <param name="store">The configuration store.</param>
    /// <param name="gate">The shared write gate; a private one is created when null (tests).</param>
    public ConfigurationUpdater(IConfigurationStore store, ConfigurationWriteGate? gate = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _ownsGate = gate is null;
        _gate = gate ?? new ConfigurationWriteGate();
    }

    /// <summary>Raised (on the saving thread) after general settings were saved.</summary>
    public event EventHandler<GeneralSettings>? GeneralSettingsSaved;

    public Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken) => _store.LoadAsync(cancellationToken);

    public async Task<GeneralSettings> UpdateGeneralAsync(Func<GeneralSettings, GeneralSettings> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var saved = await UpdateAsync(c => c with { General = change(c.General) }, cancellationToken).ConfigureAwait(false);
        GeneralSettingsSaved?.Invoke(this, saved.General);
        return saved.General;
    }

    /// <summary>
    /// Saves the general settings and the update preferences in one write (the settings window edits both).
    /// Raises <see cref="GeneralSettingsSaved"/> like <see cref="UpdateGeneralAsync"/>.
    /// </summary>
    public async Task<(GeneralSettings General, UpdateSettings Updates)> UpdateGeneralAndUpdatesAsync(
        Func<GeneralSettings, GeneralSettings> changeGeneral,
        Func<UpdateSettings, UpdateSettings> changeUpdates,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changeGeneral);
        ArgumentNullException.ThrowIfNull(changeUpdates);
        var saved = await UpdateAsync(
                c => c with { General = changeGeneral(c.General), Updates = changeUpdates(c.Updates ?? new UpdateSettings()) },
                cancellationToken)
            .ConfigureAwait(false);
        GeneralSettingsSaved?.Invoke(this, saved.General);
        return (saved.General, saved.Updates);
    }

    /// <summary>
    /// Replaces the rule list. <paramref name="change"/> receives the freshly loaded configuration (so concurrent account or
    /// import changes are seen) and returns the complete new rule list; nothing else is modified.
    /// </summary>
    public async Task<IReadOnlyList<MailRule>> UpdateRulesAsync(Func<AppConfiguration, IReadOnlyList<MailRule>> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var saved = await UpdateAsync(c => c with { Rules = change(c) ?? [] }, cancellationToken).ConfigureAwait(false);
        return saved.Rules;
    }

    /// <summary>Changes only the update preferences.</summary>
    public async Task<UpdateSettings> UpdateUpdatesAsync(Func<UpdateSettings, UpdateSettings> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var saved = await UpdateAsync(c => c with { Updates = change(c.Updates ?? new UpdateSettings()) }, cancellationToken).ConfigureAwait(false);
        return saved.Updates;
    }

    public async Task<UiPreferences> UpdateUiAsync(Func<UiPreferences, UiPreferences> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var saved = await UpdateAsync(c => c with { Ui = change(c.Ui) }, cancellationToken).ConfigureAwait(false);
        return saved.Ui;
    }

    public void Dispose()
    {
        if (_ownsGate)
        {
            _gate.Dispose();
        }
    }

    private async Task<AppConfiguration> UpdateAsync(Func<AppConfiguration, AppConfiguration> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var updated = change(current);
            await _store.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }
}
