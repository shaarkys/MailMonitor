//! Discovery, preview with duplicate detection, and apply.
use super::{ImportLedger, ImportLedgerEntry, check, sha256_hex, text::fold};
use async_trait::async_trait;
use mailmonitor_core::{
    CancellationToken,
    accounts::{AccountId, AccountSettings},
    clock::Clock,
    import::*,
    rules::MailRule,
};
use std::{
    collections::{HashMap, HashSet},
    sync::Arc,
};
use uuid::Uuid;

const ACCOUNT_KIND: &str = "account";
const RULE_KIND: &str = "rule";

pub struct DefaultImportService {
    sources: Vec<Arc<dyn ImportSource>>,
    target: Arc<dyn ImportTarget>,
    ledger: Arc<dyn ImportLedger>,
    clock: Arc<dyn Clock>,
}

impl DefaultImportService {
    pub fn new(
        sources: Vec<Arc<dyn ImportSource>>,
        target: Arc<dyn ImportTarget>,
        ledger: Arc<dyn ImportLedger>,
        clock: Arc<dyn Clock>,
    ) -> Self {
        Self { sources, target, ledger, clock }
    }

    fn source_for(&self, location: &ImportSourceLocation) -> Result<&Arc<dyn ImportSource>, ImportError> {
        self.sources
            .iter()
            .find(|s| s.kind() == location.source)
            .ok_or(ImportError::source(ImportNoticeCode::SourceFileUnreadable, "No reader is registered for this import source."))
    }
}

#[async_trait]
impl ImportService for DefaultImportService {
    async fn discover(&self, cancel: &CancellationToken) -> Result<ImportDiscoveryResult, ImportError> {
        let mut result = ImportDiscoveryResult::default();
        for source in &self.sources {
            let found = source.discover(cancel).await?;
            result.candidates.extend(found.candidates);
            result.notices.extend(found.notices);
        }
        tracing::info!(candidates = result.candidates.len(), "Import discovery finished");
        Ok(result)
    }

    async fn read(
        &self,
        location: &ImportSourceLocation,
        options: &ImportReadOptions,
        cancel: &CancellationToken,
    ) -> Result<ImportPlan, ImportError> {
        let read = self.source_for(location)?.read(location, options, cancel).await?;
        let state = self.target.load().await?;
        let index = DuplicateIndex::new(location.source, &state, &self.ledger.load().await);
        check(cancel)?;

        let mut plan_keys = HashMap::new();
        let accounts: Vec<_> = read.accounts.into_iter().map(|d| index.classify_account(d, &mut plan_keys)).collect();
        let rules: Vec<_> = read.rules.into_iter().map(|d| index.classify_rule(d)).collect();
        tracing::info!(
            source = %location.source,
            accounts = accounts.len(),
            duplicates = accounts.iter().filter(|a| a.status == ImportItemStatus::Duplicate).count(),
            rules = rules.len(),
            unsupported = read.unsupported.len(),
            "Import preview created"
        );
        Ok(ImportPlan {
            plan_id: Uuid::new_v4(),
            location: location.clone(),
            created_utc: self.clock.now_utc(),
            options: options.clone(),
            encoding_name: read.encoding_name,
            fingerprints: read.fingerprints,
            accounts,
            rules,
            general_settings: read.general_settings,
            unsupported: read.unsupported,
            notices: location.notices.iter().cloned().chain(read.notices).collect(),
        })
    }

    async fn apply(
        &self,
        plan: &ImportPlan,
        selection: &ImportSelection,
        cancel: &CancellationToken,
    ) -> Result<ImportResult, ImportError> {
        let reread = self.source_for(&plan.location)?.read(&plan.location, &plan.options, cancel).await?;
        let sorted = |fingerprints: &[ImportSourceFingerprint]| {
            let mut list = fingerprints.to_vec();
            list.sort();
            list
        };
        if sorted(&plan.fingerprints) != sorted(&reread.fingerprints) {
            tracing::warn!(source = %plan.location.source, "Import refused: the source changed after the preview");
            return Err(ImportError::SourceChanged);
        }
        let state = self.target.load().await?;
        let index = DuplicateIndex::new(plan.location.source, &state, &self.ledger.load().await);
        check(cancel)?;

        let mut apply = Apply {
            service: self,
            plan,
            selection,
            existing_accounts: state.accounts.iter().map(|a| a.id).collect(),
            index,
            account_ids: HashMap::new(),
            commit: ImportCommit::default(),
            ledger_entries: vec![],
        };
        let accounts = apply.accounts();
        let rules = apply.rules(&state);
        let Apply { mut commit, ledger_entries, .. } = apply;
        if selection.apply_general_settings {
            commit.general_settings = plan.general_settings.clone().filter(ImportedGeneralSettings::has_changes);
        }
        let general_settings_applied = commit.general_settings.is_some();
        if !commit.accounts_to_add.is_empty() || !commit.rules_to_add.is_empty() || general_settings_applied {
            self.target.commit(commit).await?;
        }

        let mut notices = vec![];
        if let Err(error) = self.ledger.append(ledger_entries).await {
            // The configuration is saved; a repeated import still recognizes the items by their content.
            tracing::warn!(error = %error.kind(), "The import ledger could not be written; the import itself was saved");
            notices.push(ImportNotice::warning(ImportNoticeCode::ApplyLedgerNotWritten));
        }
        let result = ImportResult { plan_id: plan.plan_id, accounts, rules, general_settings_applied, notices };
        tracing::info!(
            source = %plan.location.source,
            accounts = result.imported_account_count(),
            rules = result.imported_rule_count(),
            general_settings_applied,
            "Import applied"
        );
        Ok(result)
    }
}

/// State of one [`ImportService::apply`] call.
struct Apply<'a> {
    service: &'a DefaultImportService,
    plan: &'a ImportPlan,
    selection: &'a ImportSelection,
    existing_accounts: HashSet<AccountId>,
    index: DuplicateIndex,
    /// From the draft to the new account, or to the existing one when the draft is a skipped duplicate.
    account_ids: HashMap<AccountId, AccountId>,
    commit: ImportCommit,
    ledger_entries: Vec<ImportLedgerEntry>,
}

impl Apply<'_> {
    fn skips_duplicate(&self, item_id: &str, status: ImportItemStatus) -> bool {
        status == ImportItemStatus::Duplicate
            && self.selection.duplicate_actions.get(item_id).copied().unwrap_or_default() == ImportDuplicateAction::Skip
    }

    fn record(&mut self, kind: &str, hash: String, target_id: String) {
        self.ledger_entries.push(ImportLedgerEntry {
            source: self.plan.location.source.to_string(),
            kind: kind.into(),
            hash,
            target_id,
            imported_utc: self.service.clock.now_utc(),
        });
    }

    fn accounts(&mut self) -> Vec<ImportItemResult> {
        // Duplicates within the plan count only against items that are imported by this call.
        let mut imported = HashMap::new();
        self.plan.accounts.iter().map(|draft| self.account(draft, &mut imported)).collect()
    }

    fn account(&mut self, draft: &ImportedAccountDraft, imported: &mut HashMap<String, AccountId>) -> ImportItemResult {
        let result = |outcome, notices, account_id| ImportItemResult {
            item_id: draft.item_id.clone(),
            outcome,
            notices,
            account_id,
            rule_id: None,
        };
        let alternative = draft.alternative.as_ref().filter(|_| self.selection.use_alternative_for.contains(&draft.item_id));
        let mut settings = alternative.unwrap_or(&draft.settings).clone();
        let key = identity::key(&settings);
        let candidate = ImportedAccountDraft { settings: settings.clone(), ..draft.clone() };
        let mut current = self.index.classify_account(candidate, &mut HashMap::new());
        let same_in_plan = key.as_ref().and_then(|k| imported.get(k));
        if let Some(id) = same_in_plan.filter(|_| current.status != ImportItemStatus::Duplicate) {
            current.status = ImportItemStatus::Duplicate;
            current.duplicate_of = Some(*id);
            current.notices.push(ImportNotice::warning(ImportNoticeCode::AccountDuplicateInSource));
        }

        let is_selected = self.selection.account_item_ids.contains(&draft.item_id);
        if !is_selected || self.skips_duplicate(&draft.item_id, current.status) {
            if let Some(existing) = current.duplicate_of {
                self.account_ids.insert(draft.settings.id, existing);
            }
            if !is_selected {
                return result(ImportItemOutcome::NotSelected, vec![], current.duplicate_of);
            }
            current.notices.retain(is_duplicate_notice);
            return result(ImportItemOutcome::SkippedDuplicate, current.notices, current.duplicate_of);
        }

        // Imports never carry credentials, whatever the plan contains.
        settings.authentication.password_reference = None;
        if let Some(oauth) = &mut settings.authentication.oauth {
            oauth.provider_account_id = None;
        }
        let is_used = |id| self.existing_accounts.contains(&id) || self.commit.accounts_to_add.iter().any(|a| a.id == id);
        if is_used(settings.id) {
            settings.id = AccountId::new_random();
        }
        let problems = self.service.target.validate_account(&settings);
        if !problems.is_empty() {
            let notice = |p: String| ImportNotice::error(ImportNoticeCode::AccountValidationFailed).arg(p);
            return result(ImportItemOutcome::Invalid, problems.into_iter().take(5).map(notice).collect(), None);
        }
        let id = settings.id;
        self.account_ids.insert(draft.settings.id, id);
        if let Some(key) = key {
            self.record(ACCOUNT_KIND, hash_identity(&key), id.to_string());
            imported.entry(key).or_insert(id);
        }
        self.commit.accounts_to_add.push(settings);
        result(ImportItemOutcome::Imported, vec![], Some(id))
    }

    fn rules(&mut self, state: &ImportTargetState) -> Vec<ImportItemResult> {
        let mut used: HashSet<Uuid> = state.rules.iter().map(|r| r.id).collect();
        self.plan.rules.iter().map(|draft| self.rule(draft, &mut used)).collect()
    }

    fn rule(&mut self, draft: &ImportedRuleDraft, used: &mut HashSet<Uuid>) -> ImportItemResult {
        let result = |outcome, notices, rule_id| ImportItemResult {
            item_id: draft.item_id.clone(),
            outcome,
            notices,
            account_id: None,
            rule_id,
        };
        if !self.selection.rule_item_ids.contains(&draft.item_id) {
            return result(ImportItemOutcome::NotSelected, vec![], None);
        }
        let current = self.index.classify_rule(draft.clone());
        if self.skips_duplicate(&draft.item_id, current.status) {
            let notice = ImportNotice::info(ImportNoticeCode::RuleDuplicate);
            return result(ImportItemOutcome::SkippedDuplicate, vec![notice], current.duplicate_of);
        }

        let mut notices = vec![];
        let mut rule = draft.rule.as_imported_safe();
        rule.account_scope.clear();
        for id in &draft.rule.account_scope {
            let existing = self.existing_accounts.get(id);
            match self.account_ids.get(id).or(existing) {
                Some(id) if !rule.account_scope.contains(id) => rule.account_scope.push(*id),
                Some(_) => {}
                None if notices.is_empty() => {
                    // Limited to an account that is not imported: disabled, so it never applies to all accounts.
                    notices.push(ImportNotice::warning(ImportNoticeCode::ApplyRuleScopeUnresolved));
                    rule.is_enabled = false;
                }
                None => {}
            }
        }
        if !used.insert(rule.id) {
            rule.id = Uuid::new_v4();
            used.insert(rule.id);
        }
        if let Some(hash) = &draft.content_hash {
            self.record(RULE_KIND, hash.clone(), rule.id.simple().to_string());
        }
        let id = rule.id;
        self.commit.rules_to_add.push(rule);
        result(ImportItemOutcome::Imported, notices, Some(id))
    }
}

fn hash_identity(key: &str) -> String {
    sha256_hex(format!("account\n{key}").as_bytes())
}

/// Hash of what a rule does, without the properties that the import or the user change afterwards. Recognizes rules of
/// an earlier import whose ledger could not be written; never stored.
fn hash_rule_shape(rule: &MailRule) -> String {
    let shape = MailRule {
        conditions: rule.conditions.clone(),
        actions: rule.actions.clone(),
        stop_processing: rule.stop_processing,
        ..MailRule::new(Uuid::nil(), rule.name.clone())
    };
    sha256_hex(&serde_json::to_vec(&shape).unwrap_or_default())
}

fn is_duplicate_notice(notice: &ImportNotice) -> bool {
    use ImportNoticeCode::*;
    matches!(notice.code, AccountDuplicateExisting | AccountPreviouslyImported | AccountDuplicateInSource)
}

/// Duplicates against the configuration, the ledger and earlier items of the same plan.
struct DuplicateIndex {
    accounts: HashMap<String, AccountId>,
    addresses: HashSet<String>,
    display_names: HashSet<String>,
    ledger_accounts: HashMap<String, AccountId>,
    ledger_rules: HashMap<String, Uuid>,
    rule_shapes: HashMap<String, Uuid>,
}

impl DuplicateIndex {
    fn new(source: ImportSourceKind, state: &ImportTargetState, ledger: &[ImportLedgerEntry]) -> Self {
        let mut index = Self {
            accounts: HashMap::new(),
            addresses: state.accounts.iter().filter_map(identity::address_key).collect(),
            display_names: state.accounts.iter().map(|a| fold(&a.display_name)).collect(),
            ledger_accounts: HashMap::new(),
            ledger_rules: HashMap::new(),
            rule_shapes: HashMap::new(),
        };
        let key = |a: &AccountSettings| identity::key(a).map(|k| (k, a.id));
        for (key, id) in state.accounts.iter().filter_map(key) {
            index.accounts.entry(key).or_insert(id);
        }
        for rule in &state.rules {
            index.rule_shapes.entry(hash_rule_shape(rule)).or_insert(rule.id);
        }
        // Only entries whose target still exists count: a deleted item may be imported again.
        let source = source.to_string();
        for entry in ledger.iter().filter(|e| e.source == source) {
            let hash = entry.hash.clone();
            if entry.kind == ACCOUNT_KIND {
                let id = AccountId::parse(&entry.target_id).filter(|id| state.accounts.iter().any(|a| a.id == *id));
                id.map(|id| index.ledger_accounts.entry(hash).or_insert(id));
            } else if entry.kind == RULE_KIND {
                let id = Uuid::try_parse(&entry.target_id).ok().filter(|id| state.rules.iter().any(|r| r.id == *id));
                id.map(|id| index.ledger_rules.entry(hash).or_insert(id));
            }
        }
        index
    }

    /// `plan_keys` maps the identities of earlier items to their item IDs.
    fn classify_account(&self, mut draft: ImportedAccountDraft, plan_keys: &mut HashMap<String, String>) -> ImportedAccountDraft {
        use ImportNoticeCode::*;
        draft
            .notices
            .retain(|n| !is_duplicate_notice(n) && !matches!(n.code, AccountSameAddressExists | AccountDisplayNameExists));
        if draft.status == ImportItemStatus::Duplicate {
            draft.status = ImportItemStatus::Ready;
        }
        draft.duplicate_of = None;
        draft.duplicate_of_item_id = None;

        let mut duplicate = None;
        if let Some(key) = identity::key(&draft.settings) {
            if let Some(existing) = self.accounts.get(&key) {
                draft.duplicate_of = Some(*existing);
                duplicate = Some(ImportNotice::warning(AccountDuplicateExisting));
            } else if let Some(imported) = self.ledger_accounts.get(&hash_identity(&key)) {
                draft.duplicate_of = Some(*imported);
                duplicate = Some(ImportNotice::warning(AccountPreviouslyImported));
            } else if let Some(earlier) = plan_keys.get(&key) {
                draft.duplicate_of_item_id = Some(earlier.clone());
                duplicate = Some(ImportNotice::warning(AccountDuplicateInSource).arg(earlier));
            } else {
                plan_keys.insert(key, draft.item_id.clone());
            }
        }
        if let Some(notice) = duplicate {
            draft.status = ImportItemStatus::Duplicate;
            draft.notices.push(notice);
        } else if identity::address_key(&draft.settings).is_some_and(|a| self.addresses.contains(&a)) {
            draft.status = ImportItemStatus::NeedsReview;
            draft.notices.push(ImportNotice::warning(AccountSameAddressExists));
        }
        if self.display_names.contains(&fold(&draft.settings.display_name)) {
            draft.notices.push(ImportNotice::info(AccountDisplayNameExists));
        }
        draft
    }

    fn classify_rule(&self, mut draft: ImportedRuleDraft) -> ImportedRuleDraft {
        draft.notices.retain(|n| n.code != ImportNoticeCode::RuleDuplicate);
        // The ledger also recognizes imported rules that the user edited later.
        let in_ledger = draft.content_hash.as_ref().and_then(|h| self.ledger_rules.get(h));
        draft.duplicate_of = in_ledger.or_else(|| self.rule_shapes.get(&hash_rule_shape(&draft.rule))).copied();
        if draft.duplicate_of.is_some() {
            draft.status = ImportItemStatus::Duplicate;
            draft.notices.push(ImportNotice::warning(ImportNoticeCode::RuleDuplicate));
        } else if draft.status == ImportItemStatus::Duplicate {
            draft.status = ImportItemStatus::NeedsReview;
        }
        draft
    }
}
