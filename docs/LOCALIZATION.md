# Translations

All program texts are in `src/Locales/<language code>.json` (`ru`, `en`, `pt-BR`, `zh-Hans`), the code has only keys: `L.T("tabs.new_tab")`.
The Russian file is the source one and is always complete. What is missing in the chosen language is taken from `en`, then from `ru`; if it is nowhere, the key itself is shown.
A new language is a new file: neither code, nor project, nor tests need to change, it appears in settings by itself.

The system's code is in `src/Core/Localization`: `L` (texts, language choice, dates), `Languages` (matching a language to the system), `PluralRules` (number forms).

## If you change the program

- **A new text** is a new key in its area in **every** `src/Locales/<code>.json`, translated at once. Check with `python tools/locales.py`: every language is complete, no errors.
- **The meaning or the `{…}` substitutions changed**: a new key in every language, delete the old one everywhere.
  If only the wording was fixed, keep the key.
- A key is `area.name` or `area.section.name`, in English, lowercase, with `_`. It names the role, not the words (`settings.sync.connect_button`).
  Shared buttons are `common.*`. The same Russian text in different roles (a button and a title) gets different keys.
- A phrase is whole, not assembled from pieces: `L.T("profiles.delete_question", ("name", p.Name))` and `"Delete profile “{name}”?"`. Variants of a phrase are separate keys.
  A link or a bold name inside a phrase: `L.Split("bookmarks.empty_bar", "link")`, the parts before and after `{link}`.
- A number with a noun is an object with forms, chosen by an integer `count`:
  `"downloads.files": { "one": "{count} file", "few": "{count} files", "many": "{count} files", "other": "{count} files" }`.
- Write a key in code as a whole string, that is how the checks find it. If it is assembled on the fly, put a comment `// l10n-keys: beginning.*` next to it.
- A large number with separators in a text with forms: `L.Grouping(number)`; a ready string will not choose the word form. 12 or 24 hours: `L.Is24Hour`.
- Tiles and the weather site of new profiles are `sets` in `src/Assets/tablo/panel.js`: `ru`, `*` for other languages; if a language needs its own set, add its code there.
- `profiles.default_name` is only for showing the untouched name of the main profile. In a new language any translation will do; the words written into a profile are `MainName.Words`, do not change them (`docs/SYNC.md`, 5.1).
- Dates and numbers: `L.Date(time, "HH:mm")` (the pattern is for Russian, other languages get their customary one) and `L.Culture`. Not `ru-RU`.
- Do not compare or store shown text: data holds identifiers (`"history"`), the name is produced when shown.
- A `const` cannot be made from `L.T`, use `static readonly`: the language is read on first access and does not change until restart.
- **Pages and scripts** take texts from the same file: tablo uses `T("tablo.…", { name: value })` in `tablo.js`, `"@tablo.…"` in `panel.js`, `@{tablo.…}` in HTML;
  `error-page.js` and `video-window.js` get their own `L.Page("error_page.")`, `L.Page("video_window.")`; a single string into a script is `L.Quote(…)`.
- Developer logs and exceptions a person will not see are not translated: they are written in English right in the code. Russian stays in the code only as data (file formats,
  words people type); such a place goes to the list with a reason in `tests/UnitTests/LocaleFilesTests.cs`.
- `run-tests.ps1` checks (`LocaleFilesTests`): keys from code exist in `ru.json`, there are no extra ones, there is no Russian in code, comments and names. Other languages are checked by `python tools/locales.py`.
- An ambiguous text or little space: an explanation in English in `src/Locales/notes.json` (it does not get into the program).

## If you translate

- Create `src/Locales/<code>.json`: the same keys as in `ru.json`, the first line is `"@language"`, the name of the language in itself. Do not change `ru.json` or code.
- UTF-8 without BOM, indent of 2 spaces, one key per line, order as in `ru.json`.
- `{name}` are substitutions: keep all of them, their place in the phrase is free. Leave unfamiliar brackets and `\n`.
- Number forms are the CLDR categories of your language: English, German: `one`, `other`; Russian, Ukrainian, Polish: `one`, `few`, `many`, `other`;
  Japanese, Chinese: `other`; Arabic: `zero`, `one`, `two`, `few`, `many`, `other`. Forms may also be given where Russian has a plain string with `{count}`.
- Explanations of keys are in `src/Locales/notes.json`; a key with `*` applies to the whole group.
- Check: `python tools/locales.py`: what is missing, what is extra, where substitutions and forms do not match.
- Emoji: search words and section names are in `src/Locales/emoji/<code>.txt`, modeled on `ru.txt`. If there is no file, English is used, then Russian.
- Flag for the language list in settings: `src/Locales/flags/<code>.png`, 64×64, from `https://flagsapi.com/<COUNTRY>/flat/64.png` (`TR` → `tr.png`). It ships with the program and is not
  downloaded at run time. If there is no file, the translation icon is shown.

## Choosing the language

"Settings → General → Language": "System default" (the first of the Windows languages that has a file; if none, `en`) or any one found on disk.
Stored in `%APPDATA%\MyBrowser\language.txt`: only on this computer, not synced, but included in export. Applied after a restart;
the program offers it itself (`Program.Restart`, the `--restart` switch).
