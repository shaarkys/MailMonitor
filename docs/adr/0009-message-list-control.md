# ADR 0009: Message list control — Avalonia DataGrid behind the view layer

- **Status:** Accepted (decision D2)
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §8.2 (configurable columns, sorting, resizing, reordering, multi-selection, virtualization), §9 (100,000 cached records), §14
- **Related decisions:** D2 in [dependencies.md §5](../architecture/dependencies.md#5-decisions-required)

## Context

The main window needs a virtualized, sortable message table with configurable, resizable and reorderable columns and
multi-selection. Verified facts ([dependencies.md §2.1, §3, §4](../architecture/dependencies.md#21-ui-and-mvvm)):

- `Avalonia.Controls.DataGrid` 12.1.2 is MIT-licensed and works with Avalonia 12.2.1, but is marked **deprecated**
  ("only receives bug fixes"); its NuGet page points to TableView or TreeDataGrid.
- `Avalonia.Controls.TreeDataGrid` ≥ 11.2 requires a commercial Avalonia Accelerate license.
- Third-party DataGrid forks exist but have unclear long-term maintenance.

## Decision

1. Use **Avalonia.Controls.DataGrid 12.1.2** for the message list in v1.
2. Keep it **behind the view layer**: view models expose plain collections, sort/filter state and a column layout model
   (`UiPreferences.Columns` / `ColumnLayout`, `SortColumn`, `SortDescending`); no DataGrid type appears in view
   models, Application or Core. Only the message-list view (XAML and its code-behind) references the control.
3. Sorting and filtering are executed by the cache (`MessageQuery`, SQLite indexes), not by the grid, so the control
   only renders a page of rows. Phase 1 implementation note: the columns that map to a `MessageSortField`
   (`Received`, `Subject`, `SenderAddress`, `Size`) are sorted by the cache over every matching message; the remaining
   columns (account, read state, display name, attachment, flag, rule matches, status) have no cache sort field yet and
   are sorted by the grid within the loaded rows (newest 5000).
4. TreeDataGrid is **rejected** (commercial license). Track Avalonia's planned FOSS table control as the replacement.

## Consequences

- A future replacement touches one view and its column mapping, not the application.
- A deprecated control receives bug fixes only; accessibility and performance must be verified on Avalonia 12
  (headless UI tests, 100,000-row measurement in Phase 7).
- Column IDs persisted in `settings.json` are view-independent strings, so a control change does not reset layouts.

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| TreeDataGrid | Commercial license required. |
| ProDataGrid / other forks | Maintenance unclear; reconsider only if the official DataGrid regresses. |
| Custom `ListBox` + virtualization | Re-implements column resizing, reordering and keyboard/accessibility behaviour. |
| Wait for the FOSS table control | Not released; blocks Phase 1. |

## References

- [Technology and dependency assessment](../architecture/dependencies.md)
- [Configuration — UI preferences](../architecture/configuration.md#36-ui-preferences)
