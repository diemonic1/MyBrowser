# MyBrowser sync protocol

A document for an agent writing one more client (first of all Android). It gives the data format in the cloud and the merge rules:
everything that must match in all clients. How it is built into the Windows program is in `ARCHITECTURE.md`, the "Sync" section.

- Test vectors: `sync-vectors.json` next to this file (produced by the working code). First get tests passing on them, then write the rest.
- Reference: `src/Core/Sync/*.cs`, `src/Profiles/SyncHub.cs` (class `SyncHost`), `src/Core/ProfileVault.cs`. If the document and the code disagree, the code is right: fix the document.
- If you change the protocol in one client, change it here, in the vectors and in the other clients. An incompatible change means a new `Format` in `manifest`.
- **MUST / MUST NOT**: a violation corrupts data on other devices. **May**: the client decides.

## 1. The essentials in a minute

- There is no server: only the user's S3 bucket. Devices do not talk to each other directly.
- Each device writes **only** into its own folder `devices/<own id>/` and keeps a full copy of the shared data there. It only reads other folders.
- The data is a set of records "key → value, time, author". In a merge the later one wins. The order of reading files does not matter.
- A deletion is also a record (`x: true`). **The absence of a record or a file never means deletion.** An empty cloud erases nothing.
- Everything is encrypted on the device with the sync password. Files of a password-protected profile are additionally sealed with the profile key.

### What must not be done

1. MUST NOT write or delete anything in another device's folder `devices/<other id>/`. The only exception: the user removes that device from sync and has confirmed it (section 9, step 5).
2. MUST NOT treat as deleted what the client cannot display. A record the client does not understand stays with `hl: true, l: none, p: true` (section 6.6) and is published further as is.
3. MUST NOT change `s` and `d` of a record that the user on this device did not change.
4. MUST NOT write `manifest` before the files it refers to.
5. MUST NOT save the sync state before the data itself (section 7, step 6).
6. MUST NOT use one device id on two devices. After restoring from a backup or moving to another phone, take a new id.
7. MUST NOT write keys, passwords or decrypted data to the log.
8. MUST NOT silently spread a mass deletion (section 7, step 3) and silently delete a profile deleted on another device.

## 2. S3 storage

The user enters the parameters; they are the same on all devices, except the keys (a phone may have its own access key).

| Field | Value |
|---|---|
| Endpoint, region | Cloud.ru: `https://s3.cloud.ru`, `ru-central-1`. https only |
| Bucket, folder | the default folder is `mybrowser`; spaces and `/` at the ends are stripped |
| Access key | Cloud.ru: `<tenant ID>:<Key ID>`. If the tenant ID is empty or the Key ID already contains `:`, the Key ID itself is used |
| Secret key | Key Secret |

Requests: GET, PUT, DELETE of an object and `ListObjectsV2` (`list-type=2`, `prefix`, `continuation-token`, while `IsTruncated` = `true`). Path-style address: `https://server/bucket/name`.

The signature is AWS Signature V4, service `s3`:

- exactly `host;x-amz-content-sha256;x-amz-date` are signed; `x-amz-content-sha256` is the sha256 of the body (for an empty body, the sha256 of an empty string);
- in the path each piece between `/` is encoded separately, only `A-Z a-z 0-9 - . _ ~` stay unchanged; the same in the query, parameters in alphabetical order, `/` in `prefix` becomes `%2F`;
- ready examples with a signature are `s3Requests` in the vectors.

Behaviour:

- `GET manifest` with `If-None-Match: <previous ETag>`; 304 means unchanged.
- 404 means there is no file, this is not an error. But `NoSuchBucket` is a settings error.
- 429, 5xx, a dropped connection and a timeout: up to 3 attempts with pauses of 1.5 and 3 s.
- **403 `AccessDenied`: retry up to 6 times** (pauses 0.4; 0.8; 1.2… s). At Cloud.ru, after rights are granted, identical requests sometimes succeed and sometimes fail for a while. Do not retry a 403 with another code (`InvalidAccessKeyId`, `SignatureDoesNotMatch`).
- `RequestTimeTooSkewed`: the device clock is wrong, tell the user.

The key needs rights to read, list, write and delete (roles `s3e.viewer` + `s3e.editor`).

## 3. Encryption

### 3.1. Sync key

```
salt = SHA256( UTF8("MyBrowser.Sync|1|" + bucket + "|" + folder) )
key  = PBKDF2-HMAC-SHA256( UTF8( NFKC(sync password) ), salt, 600000 iterations, 32 bytes )
```

The folder is already without `/` at the ends. It takes long to compute: in the background, once. Example: `deriveKey`.

### 3.2. Any file in the cloud ("MBS1")

```
"MBS1" (4 bytes) | nonce (12) | tag (16) | ciphertext
```

- Cipher: AES-256-GCM of gzip(content), AAD = UTF8 of the full object name (`mybrowser/devices/<id>/c`). Therefore a file cannot be renamed or copied under another name.
- `nonce` is random for every write.
- If the tag does not match, the sync password is wrong (or the file is corrupted). Stop and tell the user; overwrite nothing.
- Checking the password before turning sync on: open the `manifest` of any other device. If there are no others, ask to enter the password a second time.

### 3.3. The first byte of the content

After decryption and unpacking, in all files **except `manifest`** the first byte is a flag:

- `0`: the content itself follows;
- `1`: what follows is content sealed with the profile key ("MBV1", below).

`manifest` does not have this byte, the JSON starts right away.

### 3.4. Password-protected profile ("MBV1")

The profile keys are in the record `pcrypto/<profile id>` (section 5.1):

- `PublicKey` — base64, RSA-3072, SubjectPublicKeyInfo;
- `WrappedPrivateKey` is base64 of `nonce(12) | tag(16) | ciphertext`: PKCS#8, AES-256-GCM without AAD, key = PBKDF2-HMAC-SHA256(UTF8(profile password), base64(`Salt`), `Iterations`, 32). The profile password is **not** normalized (unlike the sync password). If the tag does not match, the password is wrong.

The "MBV1" stream, all numbers little-endian:

```
"MBV1" | uint16 length of W | W = RSA-OAEP( AES key(32) | prefix(4) )
then blocks: int32 length (high bit = last block) | ciphertext | tag(16)
```

- A block is AES-256-GCM; before encryption it holds exactly 1 048 576 bytes, the last one the remainder (may be 0). The last block is always present.
- nonce = prefix(4) | int64 block number from 0. AAD = one byte: `1` for the last block, `0` for the others.
- If the stream breaks off before the last block, the file is corrupted.

Keep the private key in memory only while the profile is open, then wipe it.

### 3.5. Android/Java traps

- `Cipher` in GCM mode returns and expects `ciphertext | tag`. In MBS1 and `WrappedPrivateKey` the tag is **before** the ciphertext, in MBV1 blocks after it.
- `RSA/ECB/OAEPWithSHA-256AndMGF1Padding` takes MGF1 with SHA-1 by default. SHA-256 is needed in both places: `OAEPParameterSpec("SHA-256", "MGF1", MGF1ParameterSpec.SHA256, PSource.PSpecified.DEFAULT)`.
- `ByteBuffer` is big-endian by default: set `LITTLE_ENDIAN`.
- NFKC is `java.text.Normalizer.Form.NFKC`. PBKDF2 is `PBKDF2WithHmacSHA256` (API 26+); check on an example with Cyrillic.
- The numbers `s` and `d` (time) are `Long`, not `Int` and not `Double`.
- Keep secrets on the device through Android Keystore; exclude the state folder from Android's automatic backup (otherwise the device id gets duplicated).

## 4. A device's files

The folder `<folder>/devices/<id>/`. The id is random, 12 hex characters on Windows; any string of `a-z0-9` will do. The profile name in file names is its id.

| File | Contents | Profile key |
|---|---|---|
| `manifest` | the main file, written last | no |
| `c` | shared: settings, profiles, extensions | no |
| `p-<profile>` | profile data | yes |
| `h-<profile>` | history | yes |
| `t-<profile>` | tabs open on this device right now | yes |
| `q-<profile>` | requests to close tabs on other devices (section 5.4) | yes |
| `b-c`, `b-<profile>` | index of pictures and other files | `b-c` no, `b-<profile>` yes |
| `k-<32 hex>` | a pack of pictures; never changes, a new pack gets a new name | as for the group |
| `x-<profile>-<extension>` | extension data (only profiles without a password) | no |

"Yes" means: if the shared data has a live record `pcrypto/<profile>`, the file is written with flag `1`, otherwise with `0`.
Exception: the profile has a password here but there is no live `pcrypto`: do not write its files at all until the user decides (section 7, item 5). On PC since 2.0.153, on Android since 1.0.125.

`manifest`:

```json
{"Format":1,"Name":"Phone","Utc":"2026-12-22T19:18:23Z","Files":{"c":"<version>","p-default":"<version>"}}
```

- `Files` is all files except `k-*` and `manifest` itself. What is not in `Files` does not exist for others.
- A version is any string that changes together with the content and does not change without it. Other devices' versions are only compared for equality. Windows takes the fingerprint (section 5.3) of the content + the `PublicKey` string. Compute it from the content **before** encryption: the ciphertext differs every time.
- `Format` greater than 1: stop and ask to update the program.
- `Requests` (optional): `{"Month":"2026-12","Counts":{"GET":120,"PUT":8}}`, how many requests to the storage this device has made this month,
  for "Statistics" in settings. `Month` is by the device clock, the keys of `Counts` are HTTP methods, every attempt counts separately.
  It rides along: **`manifest` MUST NOT be sent because of these numbers alone**, otherwise the counter itself would produce requests. When showing, add up only the numbers
  of your own current month; a device that disappeared stays in the sum until the end of the month. Your own file is `requests.json` in the sync folder.
- `Call` (optional): this device's last call "send everything now" (section 7): a string, each call has its own (Windows and Android write UTC time).
  Others' values are compared only for equality: device clocks differ.

`c`, `p-*`, `h-*` share one format:

```json
{"items":{"bm/abc":{"v":{"t":"Example","u":"https://example.com/","p":""},"s":1766430000000,"d":"a1b2c3d4e5f6"},"bm/old":{"s":1766430000001,"d":"a1b2c3d4e5f6","x":true}}}
```

| Field | Meaning |
|---|---|
| `v` | value, any JSON; a deleted record has none |
| `s` | time of change, ms Unix UTC; `0` means it was on the device before the first sync |
| `d` | id of the device that made the change |
| `x` | `true`: deleted |

The fields `l`, `hl`, `p` (section 6) exist only in the local state, do not write them to the cloud.

## 5. Records

Field names start with a capital letter, exactly so. Fields with a null value are not written. Enumerations are strings (`"Google"`), time in `c` is ISO 8601 UTC. Unknown fields in a value do not break reading; when changing a record, keep them if possible.

### 5.1. Shared: the file `c`

| Key | Value |
|---|---|
| `ui/<Setting>` | value of a `UiSettings` property (`src/Core/Models.cs`) |
| `ui/WeatherOn`, `ui/WeatherCity`, `ui/WeatherFahrenheit`, `ui/WeatherColored`, `ui/WeatherSize`, `ui/WeatherSite`, `ui/WeatherSiteUrl` | weather on the phones' home screen (Android since 1.0.155). Windows has no such settings: it keeps and passes them on (6.6) |
| `profile/<id>` | `{"n":"name","b":background notifications,"c":"created"}`. The main profile is id `default`, always exists, has no password |
| `pname/default` | a word the user typed themselves as the main profile's name although it matched the default name. Usually there is no record |
| `pcrypto/<id>` | `{"Salt","Iterations","WrappedPrivateKey","PublicKey"}`: the profile has a password |
| `pcolor/<id>` | `"#RRGGBB"`: a profile color chosen by hand. Not chosen means no record |
| `avatar/<id>` | `"b:<fingerprint>"`: png, group `c` |
| `ext/<extension id>` | `{"s":"Store"}` or `{"s":"Unpacked","k":"key","h":"b:<zip fingerprint>"}`; both also have `"n"` (display name) and `"i"` (icon, base64 of a png up to 8 KB, without `b:`, lies right in the record) |

`n` and `i` only add: if the record has them, leave them as they are, even if the name here is in another language; if not, fill in your own. Otherwise devices would overwrite each other's in circles.
Do not fear records without `n`: an old version made them, show the id.

The profile id comes from the cloud and ends up in paths: accept only `A-Za-z0-9-_`, up to 64 characters.

**Profile color** (vectors: `profileColor`). Until the user has chosen one, the color is computed from the id and stored nowhere, so it is the same on all devices at once:

```
h = 2166136261;  for each UTF-8 byte of the id:  h = ((h xor byte) * 16777619) mod 2^32        (FNV-1a, 32 bit)
color = set[h mod 12]        h is unsigned: in Java/Kotlin use toUInt() or Integer.remainderUnsigned
set = #FF4060 #C43300 #EE7430 #946320 #C29200 #8AA80F #0A8F35 #22AD96 #107C96 #1FA2FF #2F5FD0 #CC1A73
```

- The set and its order MUST NOT be changed: everyone's colors would change, and on devices with different versions they would diverge.
- Only the user creates the record, by choosing a color. A computed color MUST NOT be written to `pcolor`. Write in capitals, read any case.
- "Restore the default color" deletes the record (`x`): on other devices the color becomes computed again.
- A separate record rather than a field in `profile/<id>` because an old version, on renaming a profile, would write it back without the color. An unknown record it passes on as is (6.6).
- Not "#RRGGBB" or an unsuitable id: skip it: the local color does not change, the record stays as is. If there is no profile with that id here yet, leave it waiting (`p`). Apply `profile/` first, then `pcolor/`.
- When deleting a profile, delete `pcolor` too. On another device, while the user has not answered whether to delete the profile there as well, do not reset its color (`hl`, `l` = color); "Keep" does `change` for `pcolor` too.
- The letter on the color is white; if `299·R + 587·G + 114·B > 160000`, it is dark (`#1A1A1A`). On the set it is white everywhere.

**The fields of `profile/<id>` are merged separately** (vectors: `profileFields`; PC since 2.0.184, Android since 1.0.142). `n` and `b` lie in one record, and a device that has not yet seen another's rename would write it whole, bringing back the old name. After merge, for every live profile record that diff recognized as changed here:

```
was   = expected before diff;  mine = the device's snapshot;  changed(f) = was[f] != mine[f]
other = the latest (s, d) among: the shared record before diff, live records of this key in the other devices' files read now
they_are_later = (other.s, other.d) > (s after diff, me)
result = other.v;  for f of n, b: changed(f) and (not they_are_later or other.v[f] == was[f]) → result[f] = mine[f]
result != items[k].v → change(k, result);  l, hl, p by the difference of the local view from the new shared one
```

- If the same field was changed on both, the later wins, as for all records. A deleted record (`x`) is not merged.
- The format is the same, old versions need nothing, but they still write the whole record. Not covered: two passes within the same seconds when neither has yet seen the other's file.

**Name of the main profile** (vectors: `mainName`). Until the user has changed it, each device shows the default name in its own language. Untouchedness is not stored but computed:

```
WORDS = "Основной", "Main"
untouched = n of profile/default is in WORDS  and  n is not equal to the value of a live record pname/default
show: untouched → the default name in the interface language; otherwise → n
```

- The comparison is exact. Only for the `default` profile; other profiles' names are always shown as is.
- `n` of an untouched name is whatever word was written: it MUST NOT be rewritten on display, language change or program update. Therefore there is no data migration, devices have nothing to argue about, and old clients see an ordinary name.
- `WORDS` MUST NOT be changed or extended, even when a new language appears: a client with a different list would take the new word for a typed one. When creating a profile, write `n` from `WORDS`: «Основной» for Russian, "Main" for any other language.
- The user renamed the main profile: `n` = what was typed. If they typed one of `WORDS`, also `pname/default` = that word, in the same pass. If a record with that word already exists and `n` changed, then after diff, before merge, `change(pname/default, same word)` with the same `s` as `profile/default`: otherwise the mark of another device where a different word was typed while offline would be newer, and the name older. Typing what is already shown is not an edit, write nothing.
- `pname/default` is never deleted: after a different name it affects nothing. Not a string: skip it. `pname/` with another id is an unknown record (6.6).
- **The default name must not beat a typed one.** Two rules of the first sync, merge changes nowhere else:
  1. diff, there is no `profile/default` record yet, no `join`, the name is untouched → `s = 1` instead of `now`. A device connected to an empty cloud at the same time wins if a name was typed on it; one that joined later (`s = 0`) does not.
  2. `join`, after merge: a name is typed here but in the shared data it is untouched → `change(profile/default, shared value with n = local)`; if the local one is one of `WORDS`, `pname/default` likewise. Other fields come from the cloud.
     The previous local value stays in `l`, `hl` and `p` by its difference from the new one. If both names are typed, the cloud prevails, as for all records.

Why so:

- A separate record rather than a field in `profile/<id>`, as with the color: an old PC, on toggling profile notifications, would write it without the field. Old versions pass an unknown record on.
- The mark is on the typed name, not the untouched one: most profiles are untouched, and they need neither a record nor a migration. An error or loss of the record changes only the shown word: «Основной» instead of "Main" or the reverse.
- An old client (PC before 2.0.181, Android up to 1.0.139 inclusive) shows `n` as is. If a profile is named one of `WORDS` on it, new ones will consider the name untouched: there is nothing to tell them apart by.
- Saving the same thing that is shown is not an edit: the rename window is also opened and closed just so, and a name pinned by that would stop following the language.

Profile password:

- `pcrypto` changed but `PublicKey` is the same: the password was changed; keys and data are the same, just take the new record.
- `PublicKey` is different or appeared for a profile that has no password here: **do not sync** the profile until the user enters that password; tell them so. After entry use the keys received, do not create your own.
- Do not read or publish a profile without the private key in memory (closed); its files stay as before in your `manifest`. One exception is the next item.
- **Seal the former files with the profile key.** There is a live `pcrypto`, but **your own** folder holds files of this profile with flag `0`: the password was entered on another device but not yet here, or was set on a closed profile.
  The client MUST, without opening the profile or asking for the password, take them from its own folder and write them under the same names with flag `1`: the `PublicKey` from `pcrypto` is enough for this.
  - Applies to `p-`, `h-`, `t-`, `q-`, `b-` and `k-`; `x-*` of a password-protected profile are deleted. The content does not change: neither records nor their `s` and `d`. Do not touch local data and state, do not add new edits: they go out when the password is entered.
  - Packs are written under new names, the `b-` with references to them after them, `manifest` last, old packs are deleted only afterwards. If interrupted, the next pass repeats from the old packs. "Quiet" files do not wait.
  - A file with flag `1` under a former key (the password was removed and set again) cannot be reread without the private key: leave it as is until the profile is opened.
  - The file version changes and other devices read it once more; this is harmless. The format and protocol are the same, old versions need nothing.
  - Another device's folder cannot be sealed (section 1): the files of a switched-off device stay as before until it comes online.
  - PC since 2.0.178 (`SyncEngine.SealOwnAsync`). Android (`SyncEngine.reseal`) since 1.0.135; since 1.0.126 only for a closed profile.

**Weather of the phones' home screen.** `On`, `Fahrenheit`, `Colored`: `true`/`false`; `Size`: a whole number 50–150, percent; `Site`: `"Yandex"`, `"Gismeteo"`, `"WeatherCom"`, `"Other"`; `SiteUrl`: a string as typed; `City`: `{"Name","Region","Latitude","Longitude"}`, no record means no city is chosen.

- These names MUST NOT be used in `UiSettings` with another meaning. The weather of the PC start page is separate (`f/tablo/…`), do not connect the two.
- A value that is broken, unknown or out of range changes nothing on the device; the record stays as is.
- Weather nobody has set up (all seven at their first values) is not sent: in diff such keys without `items[k]` are skipped. The first change sends the whole set; from then on these are ordinary records.
- The first meeting: if `items` has none of these keys, then before diff merge these keys from the other devices' files. They become `hl, p` without `l`, diff puts the local value into `l`, and the cloud's is applied. Otherwise with equal `s = 0` the larger device id would win, and in the first pass after an update the local values would (`s = now`).

### 5.2. Profile: the files `p-<profile>` and `h-<profile>`

| Key | Value |
|---|---|
| `site/<id>` | app: `{"Id","Url","Name","IconUrl"?,"Preload","KeepAlive","Extra"}`. `Extra` means behind the "⋯" button |
| `sites` | order of apps: array of ids |
| `pins` | pinned extensions: array of ids |
| `exh/<extension id>` | `true`: the extension is removed from this profile |
| `ns/<site>` | `true` / `false`: the site may / may not send notifications. The site is its address in one form: scheme `http` or `https`, host in lowercase (punycode), the port only if it is not the usual one, nothing after it: `ns/https://calendar.google.com`. Skip any other key or value (6.6). PC since 2.0.213 |
| `bm/<id>` | bookmark: `{"t":"title","u":"address"?,"f":"where imported from"?,"p":"folder id"}`. No `u` means a folder. `p` = `""` is the bookmarks bar |
| `bmo/<folder id>` | order inside a folder: array of ids; `bmo/` (empty id) is the bar |
| `hb/<id>` | site button of the phone's home screen: `{"u":"address","n":"caption"}` (`n` may be empty). Windows has none: it keeps and passes them on (6.6) |
| `hbo` | order of these buttons: array of ids; those not in it go to the end, by id |
| `f/<path>` | file: `"b:<fingerprint>"`, group `<profile>` |
| `h/<id>` | file `h-*`: `{"u":"address","t":"title","d":time in ms,"s":"app id"?}` |

**Order and tree.** The order and the items themselves change independently, therefore when showing and applying:

1. Items go by the order list; those not in it go to the end, by id (comparison by character codes).
2. Ids from the order that no longer exist are skipped.
3. If a bookmark's folder is deleted, is not a folder, or a cycle arose (folders were moved into each other on different devices), the bookmark goes onto the bar. Check by walking ids in ascending order: then everyone gets the same result (`SyncProfile.ApplyBookmarks`).

An empty order list is not written. When deleting a folder, delete also the records of all its contents and its `bmo/`.

**Answers about notifications (`ns/`).** An answer is changed but **never deleted**: its absence on a device is not a deletion.
Every device had its own answers before they were synced, and which one is later is unknown, so the first appearance is `s = 2` for `true` and `s = 1` for `false`: the permission wins, any later change is newer than both.
On PC the engine acts by its own copy: the profile data holds the answers, and the engine is brought to them when it starts and when they arrive. Incognito answers are not kept.
A client that asks about notifications by itself MAY support the record; otherwise it passes it on (6.6).

**History.** No more than 5000 records, newest first. A record pushed out by the limit is **not deleted through `x`**, it is simply dropped from the state; `x` only when the user deleted it. The id of a new record is random (16 hex).

**`f/` files** are only these paths; discard a path with `..`, `\` or `:`:

| Path | What it is |
|---|---|
| `icons/<app id>.png` | app icon |
| `tab-icons/<site>.png` | site icon (host without a leading `www.`); in the name everything except letters, digits, `.` and `-` is replaced by `_`. Its disappearance here is not a deletion: it is a cache |
| `bookmark-icons/p_<sha1 hex>.png`, `bookmark-icons/pinned.txt` | bookmark icon, sha1 of the UTF8 address without `#anchor`, without a trailing `/`, in lowercase; `pinned.txt` lists the addresses of bookmarks whose icon was chosen by hand, one per line |
| `tablo/settings.json`, `tablo/wallpaper` | settings of the PC's built-in start page (tablo) and custom wallpaper (a picture of any format). Only these two names. A client without tablo passes them on as is (6.6) |

Take icons from pages the user opened; if a bookmarked site has no icon, it may be fetched in the background from the site root (`/apple-touch-icon.png`, `/favicon.ico`, `<link rel=icon>` of the main page). Do NOT request the full bookmark address in the background (such a request has already triggered the user's webhooks), and do not request local network addresses at all.

### 5.3. Pictures: index and packs

Fingerprint = the first 40 hex characters of the SHA-256 of the content (vector: `hash`).

`b-<group>` is `{"<fingerprint>":{"Pack":"k-…","Offset":0,"Length":123}}`. There are service keys `seal:…` with an empty `Pack`: skip them.

- Finding a picture: among devices whose `manifest` contains `b-<group>`, find the fingerprint → download the pack → cut out `Offset`, `Length` → **verify the fingerprint**. Not found: leave the record waiting (`p`) and try another time.
- An index refers only to packs of **its own** folder. A client puts a picture received from another device into its own pack: the source device may disappear.
- Packs are ~6 MB. Packs first, then `b-*`, then `manifest`.
- A password was set on or removed from a profile: its packs and index are written anew under new names, old ones are deleted.
- Delete your own `k-*` that the index no longer refers to after writing `manifest`.

### 5.4. Tabs and extension data

- `t-<profile>` is an array `[{"Id":"…","Url":"https://…","Title":"…"}]`, http(s) only. It is not merged: each device has its own group of tabs, and only it writes it.
  `Id` is constant while the tab is open (survives a restart), only `A-Za-z0-9-_`; a tab opened anew has a new one. No `Id` (old version): such a tab cannot be closed remotely, do not show the cross.
  All tabs closed: `[]` is sent, so others learn there are no tabs.
  Incognito tabs and another profile's tabs open in this profile's window are not written here (section 8).
- `q-<profile>` is `{"<device id>":[{"Id":"…","Url":"…","At":<ms UTC>}]}`: a request to close a tab on that device. No requests: `{}`; if there was no file yet, do not create an empty one.
  - The one asked: on every pass looks for others' `q-*` with a new version and closes tabs where **both `Id` and `Url`** match (moved to another address means it is in use, do not touch). Having closed, send your `t-*` in the same pass.
  - The one asking: hides the tab at once and sends `q-*` as an ordinary edit (in 5 s). The request is withdrawn when that device's `t-*` no longer has such an `Id` + `Url` pair, when its folder is gone, or after 30 days.
- Read others' `t-*` of the open profile in a pass only if their version changed. Display: the device choice above the tab list is visible only if at least one other device has tabs.
  A click opens a copy here; the tab stays on that device. A new tab always opens here.
- `x-*` is a zip with the folders `Local Extension Settings/`, `Sync Extension Settings/` and the like (Chromium LevelDB). Needed once, at the first installation of the extension. A client without Chrome extensions neither reads nor writes it.

## 6. State and merging

For each partition (`c`, `p-*`, `h-*`) the client keeps a state: `items` (records) and `seen` (device id → version of its file already merged here). A record in the state has local fields:

- `hl`: the local view differs from the shared one; then `l` is the local value (no `l` means there is no record here);
- `p`: came from another device and is not yet applied here.

`shared(i)` = none if `x`, otherwise `v`. **`expected(i)`** = `l` if `hl`, otherwise `shared(i)`. This is what must be on the device if the user changed nothing.

Compare values as JSON values or in one canonical form of your own. Keep another's `v` as it came.

### 6.1. Finding your own edits (diff)

`local` is a snapshot of the device data as "key → value", `now` is the clock, `me` is your id, `join` is section 6.4.

```
for each (k, v) in local:
    no items[k]             → items[k] = {v, s: join or k starts with "f/tablo/" ? 0 : now, d: me}
                              (k starts with "ns/", not join → s = 2 for true, 1 for false, see 5.2)
                              (k = "profile/default", name untouched and not join → s = 1, see 5.1)
    v == expected           → nothing
    not x and v == items[k].v → remove l, hl, p           (returned to shared)
    k = "ui/SpecialTabs"   → change(k, v)                (the record exists only if the user chose, see 6.6)
    k starts with "ui/", p and hl and no l → l = v        (the setting appeared after an update, not an edit)
    k starts with "f/tablo/", hl and no l, not x → l = v, p = true   (another's tablo not yet applied: your old one is not an edit)
    k starts with "ns/", hl and no l and no p, not x → l = v, p = true   (accepted by a version that did not know it)
    otherwise               → change(k, v)
for each items[k] not in local: k starts with "f/tablo/", hl and no l, not x → p = true
for each items[k] not in local and expected exists:
    x                       → remove l, hl, p
    k = "ui/SpecialTabs"    → hl = true, no l, p = true     (an older version lost it: apply again, do not delete)
    k starts with "ns/"     → hl = true, no l, p = true     (the same)
    k starts with "f/tab-icons/" → hl = true, no l, p = false   (the cache was cleared, this is not a deletion)
    otherwise               → change(k, deleted)

change(k, v): v or x; s = max(now, previous s + 1); d = me; remove l, hl, p
```

### 6.2. Merging others' data (merge)

```
for each (k, r) from another's file:
    no items[k]: r.x and r.s < now − 180 days → skip
                  otherwise items[k] = r; if not r.x: hl = true, no l, p = true
    r.s < i.s, or r.s == i.s and r.d <= i.d (by character codes) → skip
    otherwise: here = expected(i); take v, s, d, x from r;
           hl = (here != shared), l = here if hl; p = hl
then drop deleted (x) ones without hl older than 180 days
```

After merge, the separate fields of `profile/<id>` are merged (5.1).

### 6.3. After applying

Take the snapshot again. For each applied record: `hl = (snapshot != shared)`, `l = snapshot`, `p = false`. For records that changed along the way (order, folder), the same without `p`. If applying failed (a picture did not download), leave `p`.

### 6.4. First connection (`join`)

The partition has no state yet, but the cloud has it. Then the cloud prevails: your records get `s = 0`.

Before diff you MUST replace your ids with the cloud ones, otherwise everything doubles (`SyncProfile.AdoptIds`):

- an app: the same address ignoring case and a trailing `/`;
- a bookmark: the same folder, title and address; walk from top to bottom so that folders match first.

The cloud is empty: `s = now` (an untouched main profile name: `s = 1`). A main profile name typed here beats an untouched one from the cloud (5.1).

### 6.5. The order is "diff, then merge"

Your own edits first, then others'. The reverse is not allowed: what was merged but not applied would look like the user's edit.

### 6.6. A client cannot do everything

Android will lack much: sidebars, Chrome extensions. For such records:

- do not put them into `local` and do not mark them "applied": they stay `hl, p` without `l`, `expected` = none, and diff does not touch them;
- keep publishing them in your own file as is: every device's copy is complete;
- the pictures of such records (`ext/*`, up to ~8 MB) need not be stored or uploaded;
- if a client **starts** supporting a key, apply the cloud value first and only then include the key in `local`. diff has a correction for this only for `ui/`.

**An older version on the same data.** If an older version of the client may be launched on this device again (on Windows, a copy from another folder), it will take for deleted a record
that it does not know but that lies in the state as applied. Windows keeps `pcolor/` on disk as unknown (`hl`, `p`, without `l`), and the real marks next to it, in the local field `own`
(`SyncState.ForDisk`); an older version discards it. Do not write `own` to the cloud. `ui/SpecialTabs` is stored the same way. For it "not chosen" is `null`, and then there is no record;
therefore its disappearance from `config.json` is neither a deletion nor an edit. Other `ui/` are not protected this way: make a new setting the same kind (`SyncState.LateSetting`).
`own` does not help new records: Windows 2.0.151–2.0.181 understands this field on any record, decides the record is applied and deletes it. Therefore `pname/default` and, in the state of a profile, `ns/` are stored as unknown without `own` and are applied again after every launch (for `ns/` diff sees the same value and settles the record; a different one is the user's edit). Android is only installed over itself and does not need this.

A client that shows bookmarks but cannot change the order still includes `sites` and `bmo/*` in `local` as it has them after applying.

## 7. One pass

1. Read the other devices' `manifest` (`If-None-Match`). The device list is `ListObjectsV2` over `<folder>/devices/`: at startup and once every 15 minutes. If your own `manifest` is not in the cloud but was before, the cloud was cleared: forget what was sent and send everything anew.
   If the `manifest` is there but some files or packs it refers to are not, forget those and send them again: another device removed this one (section 9, step 5), and a `manifest` was written before that was noticed.
2. Partition `c`, then profiles: `p-*`, `h-*`. Download only files whose version differs from `seen`.
3. Snapshot → mass deletion check → diff → merge. If 20 or more bookmarks and apps disappeared and that is no less than half, ask "Delete everywhere" / "Restore"; until answered do not apply or publish the partition. "Restore": missing records get `hl = true`, no `l`, `p = true`.
4. Apply the pending (`p`) to the data as it is **now**: the user may have changed something while the network was busy. Change data on one thread, briefly.
5. A profile deleted on another device: ask "Delete" here or "Keep" (then `change` with the previous value, and it comes back for everyone).
   Bring back at once everything that belongs to it: `profile`, `pcrypto`, `pcolor`, `avatar`. Until answered do not touch the color and the avatar file: once the deletion is applied there is nothing to bring back.
   - Renamed here before the answer: it has come alive for everyone: bring back the other records in the same pass (PC and Android).
   - Renamed later than it was deleted there but before the deletion arrived: the name wins, while the other records are deleted. It can be told apart from a removed password by that device's `c` file: `profile` and `pcrypto` were deleted at the same instant
     (equal `s` and `d`): the whole profile was deleted, bring the records back. The protocol does not change. Present on PC (`ProfileRecords.RestoreRevived`) and on Android since 1.0.125.
   - The profile is alive, `pcrypto` is deleted, but there is a password here: the password was removed there, or an old version brought the profile back without keys; they cannot be told apart by the records. Do not send files; ask: restore the password for everyone or remove it here too.
6. Save the data to disk, **then** the state. If interrupted between them, the record is applied once more, which is harmless; the other way round, old data would be taken for a new edit.
7. Send the changed files: `c`, `p-`, `h-`, `t-`, `k-`, `x-`, then `b-`, `manifest` last. Only after `manifest` record on disk what was sent. If interrupted, next time be sure to finish writing `manifest`, even if there are no new edits.
8. Delete the excess from your folder: files of deleted profiles, unneeded `k-*`.

Store what was sent together with the sync key fingerprint: if the password, bucket or folder changed, send everything anew.

**The Windows rhythm:** 5 s after an edit; a check once a minute; less often after an error, up to 10 minutes. On Android: the same while the app is on screen, a pass on opening and on going to the background; in the background no more often than WorkManager allows (15 minutes). At rest a pass MUST do without writing to the cloud or to disk.

**History and tabs** (`h-*`, `t-*`) are "quiet": they are sent 5 minutes after they changed and do not ride along with other files (the previous version stays in `manifest`). They do not wait if the file is not in the cloud yet or is not sealed with the current profile key (a password was set, changed or removed).
At once: if the user opened the sync window, if the browser is closed by any regular way (on a phone, leaves the screen), or if a tab was closed on request of another device.

**The call.** When the sync window is opened, the device writes a new `Call` into its `manifest` (this is the only case when `manifest` is sent without other changes) and for two minutes,
while the window is open, checks the cloud every 5 seconds. Others see it during their ordinary check, that is, within a minute.

- On seeing a `Call` you have not answered yet, send the "quiet" files (`h-*`, `t-*`) in the same pass too, without waiting five minutes. Nothing to send: write nothing.
- Remember the call as answered only **after** a successful send. Keeping it in memory is enough: after a restart an extra answer is harmless.
- The answer **MUST NOT** change your own `Call`, otherwise devices would wake each other in circles.
- `Call` stays in subsequent `manifest`s until the program is restarted: otherwise an edit right after the call would erase it before it is seen.
- No `Call` means no call (old version or restart). A phone in the background does not check the cloud and does not see the call, but it sent its data when leaving the screen.

**Status color** (the icon, the ring around the profile): green means everything except history and tabs is synced; white means there are unsent edits (bookmarks, settings, apps…) or a sync the user started is running;
red means an error. History and tabs never change the color.

When the **sync window** is opened, a pass starts at once; it has no separate "Sync now" button. Inside is a collapsed "Sync log": what was sent and received and when (only counts, without names or addresses; kept on the device).

Free in Cloud.ru per month: 15 GB, 1M GET, 100k PUT and LIST.

Before closing, encrypting or deleting a profile, wait for the pass to finish: otherwise it would write an open file into an already closed folder.

## 8. What is synced

| | |
|---|---|
| Yes | profiles, their names (except the untouched main profile name) and colors, apps, bookmarks, history, settings, icons, avatars, answers about site notifications, start page (tablo), extension list, home screen buttons of phones and their weather settings, open tabs (each device has its own; from others they can be opened here and closed there), extension names and icons |
| Once | extension data, at the first installation |
| No | sign-ins and cookies, window positions and sizes, downloads, notifications, "do not disturb", extension on/off (they arrive switched off) and the "in incognito mode" permission |
| Never | incognito: no tabs, no history, no addresses or icons, no downloads, no site sound chosen there; tabs of other profiles (another's tab goes into its own profile's files, and even then only history) |
| No, `ui/` | the properties in `SyncHost.OwnSettings` in `SyncHub.cs` (monitor, downloads folder, hardware acceleration, auto-import…) |

`ui/` settings: a client applies those it has and that mean the same (for example `SearchEngine`, `AccentColor`, `StartUrl`, `MutedSites`), the rest follow section 6.6. `SpecialTabs` (`"Outline"` / `"Bar"`, how special tabs are marked on PC) is not needed by a phone: pass it on as is. Do not write a setting needed only by the phone under an existing name; decide with the user whether to sync it at all. Decided so for the weather, 29.12.2026.

## 9. Connecting a device

Fields: endpoint, region, tenant ID (Cloud.ru only), bucket, folder, Key ID, Key Secret, device name, sync password (8 characters or more).

1. "Test connection": write `devices/<id>/test`, read, compare, delete; then the list and others' `manifest` (this checks the password too).
2. Calculate the upload size without sending and show it.
3. Ask for consent. Before it only the test file goes to the cloud.
4. Disconnecting: data on the device stays; deleting your folder in the cloud is the user's choice.
5. Removing another device (PC since 2.0.204, Android since 1.0.157): only by a button and after a confirmation that names the device and says its copy is deleted for good. Never automatically, however long it has been silent:
   its folder may hold changes nobody has received yet. Not during a pass. Delete everything in `devices/<id>/`, `manifest` **last**: if interrupted, the device stays in the list and can be removed again.
   Nothing is deleted on any device. A removed device that is still connected notices the loss at its next listing (section 7, step 1), sends its copy anew and is back in the list.

## 10. Work order for the agent

1. Read this file, then `src/Core/Sync/SyncState.cs`, `SyncEngine.cs`, `SyncProfile.cs`.
2. Encryption and signing. Tests on `sync-vectors.json`: `deriveKey`, `hash`, `sealedFiles`, `passwordProfile`, `profileColor`, `mainName`, `s3Requests`.
3. `diff` and `merge` as pure functions, without Android. Tests: the `diff` and `merge` sections of the vectors (`state`, `local`/`remote` → `result`).
4. A pass over a "storage" interface (get, put, delete, list) with an in-memory fake. Tests on two "devices": the list is below.
5. A real S3: first in a **separate folder** (for example `mybrowser-test`), not in the user's working folder.
6. Exchange with the Windows version in a test folder, both ways. Only then the working one.

Checks on two devices (the Windows version passes them):

- a repeated pass without changes writes nothing to the cloud or to disk; the same after a restart;
- connecting a second device with similar bookmarks and apps: no duplicates, settings from the cloud;
- simultaneously: on one renamed and added to a folder, on the other deleted that folder: what was added is not lost, trees are identical;
- folders moved into each other: trees are identical, bookmarks intact;
- deletion of a bookmark, an app and history reaches the second;
- 5000 history records plus 10 new ones on another device: lists are identical, then rest;
- the cloud was cleared: everything is intact on devices, copies are sent anew;
- more than half of the bookmarks disappeared: not spread without an answer, "Restore" brings back, "Delete everywhere" deletes;
- a password-protected profile: not readable before the password is entered, after it the data arrived and an edit went back; the first byte of its files is `1`;
- wrong sync password: a clear error, nothing changed in the cloud;
- the sync password was changed: no files under the old key remain in your folder;
- an interruption while writing `manifest`: the next pass finishes it, pictures do not go a second time;
- the call: tabs are sent at once and once, the answer does not become a call; sending the answer or the call itself was interrupted: it is repeated;
- **records unknown to the client** (`ui/Unknown`, `ext/…`) are alive on the second device after the client's pass, `s` and `d` unchanged.
