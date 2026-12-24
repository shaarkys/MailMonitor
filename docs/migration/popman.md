# Importing from PopMan

**File > Import** reads the accounts, rules and settings of PopMan 1.3 and creates matching entries in MailMonitor. PopMan itself is never
changed, and MailMonitor does not need it afterwards.

## How to import

1. Close PopMan, so that its latest settings are saved.
2. Choose **File > Import**. An installed PopMan is found automatically; for a portable copy select its folder or its `PopMan.ini`.
3. Check the preview. Every account and rule can be left out, and each one shows what will be different.
4. Import, then enter the password of each account and test the connection.

To convert only rules, open **Tools > Rules** and choose **Paste PopMan rules…**.

## What happens to your data

| In PopMan | In MailMonitor |
| --- | --- |
| Accounts | Name, server, port, user name, checking interval, colour. Accounts that already exist are skipped unless you add them again. |
| Passwords and Gmail sign-ins | **Never imported or decoded.** Enter the password again; Gmail needs an app password. |
| Unencrypted POP3 or IMAP | Encryption becomes required (STARTTLS on the same port, or SSL/TLS). |
| Microsoft mailboxes | Need sign-in with Microsoft instead of a password. |
| Rules | Imported in simulation: they do nothing on the server until you activate them. |
| `Delete` in a rule | Move to the Trash, and only after you allow it. |
| `MarkForDelete` | Mark for deletion |
| `NotNew` | Don't notify |
| `PrependSubject` | A category; the subject on the server is never changed. |
| `Open`, `Print` | Not supported. The rule is imported but disabled. |
| Black list | A rule in simulation |
| White list | A rule that protects these senders |
| Notifications, do-not-disturb, tray, language | Imported where MailMonitor has the same setting |
| Read state, log files | Not imported |

Importing twice does not create duplicates. Only PopMan 1.3 settings are supported; anything not recognized is listed in the preview.
