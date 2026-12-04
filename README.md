# Fetchly

A fast, native Windows download manager inspired by JDownloader 2. It splits files into parallel connections, checks and
groups your links before downloading, resumes anything that was interrupted, and wraps it all in a modern dark/light
WPF interface.

- **Platform:** Windows 10 / 11 (x64), .NET 8, WPF. No third-party UI libraries.
- **External dependencies:** [MonoTorrent](https://github.com/alanmcgovern/monotorrent) (BitTorrent engine), [SharpCompress](https://github.com/adamhathcock/sharpcompress) (archive extraction) and
  `System.Security.Cryptography.ProtectedData` (Windows DPAPI for stored passwords).
- **Status:** the engine and link handling are covered by an automated test suite (143 tests, local HTTP/FTP servers and a local BitTorrent swarm, no
  internet needed). The WPF front end was verified by hand. Anything that was *not* exercised is listed under
  [Known limitations](#known-limitations).

---

## Contents

1. [Quick start](#quick-start)
2. [Using Fetchly](#using-fetchly)
3. [Features in detail](#features-in-detail)
4. [Settings reference](#settings-reference)
5. [Integration: browser, scripts, folder watch](#integration-browser-scripts-folder-watch)
6. [Data, privacy and security](#data-privacy-and-security)
7. [Comparison with JDownloader 2](#comparison-with-jdownloader-2)
8. [Known limitations](#known-limitations)
9. [Building, testing, publishing](#building-testing-publishing)
10. [Architecture](#architecture)
11. [Troubleshooting](#troubleshooting)

---

## Quick start

**Run a build**

```powershell
.\dist\Fetchly\Fetchly.exe
```

The framework-dependent build needs the **.NET 8 Desktop Runtime**. If you don't want to install it, build the standalone
version (`.\publish.ps1 -Mode self`, one big `Fetchly.exe`, no runtime needed).

**Add your first download**

1. Press **Ctrl+N** (or **Add links**) and paste one or more URLs. Fetchly finds links inside any pasted text.
2. The links appear in **Link Grabber** with their real file name, size and online status.
3. Press **Add all to downloads**, then **Start**.

Shortcut: copy a link to a file (the clipboard monitor is on by default) and it shows up in Link Grabber on its own.

**Try it without the internet**

```powershell
dotnet run --project tools/DemoServer          # serves http://127.0.0.1:8099
```

Then add `http://127.0.0.1:8099/page` (a page that links to four generated files) or
`http://127.0.0.1:8099/gen/test.zip?mb=300&kbps=2000` (a 300 MB file, 2 MB/s per connection).


**Try torrents without the internet**

```powershell
dotnet run --project tools/TorrentSeeder -- C:\temp\seed 200 6999      # creates a 200 MB payload + demo-video.torrent and seeds it
```

Then in Fetchly: *Settings → Torrents →* **Extra peers** `127.0.0.1:6999` (and optionally disable DHT), and open
`C:\temp\seed\demo-video.torrent` (Add links → Import file…, or drag it onto the window).

**Portable mode:** put an empty file called `portable.txt` next to `Fetchly.exe`. Settings, the download list, history
and logs are then stored in a `data` folder beside it instead of `%AppData%\Fetchly`.

---

## Using Fetchly

### The window

| Area | What it does |
|---|---|
| **Downloads** | The queue, grouped by package. Progress, speed, ETA and status per link; package totals in each header. Select one link to see its live connection map at the bottom. |
| **Link Grabber** | Staging area. Links are checked here (name, size, online/offline) and can be reviewed, filtered, regrouped or discarded before they enter the queue. |
| **History** | Every finished download, with open-file / show-in-folder / download-again. |
| **Log** | What the engine is doing; also written to `logs\` as daily files. |
| **Settings** | Eleven categories, described [below](#settings-reference). |
| Left-bottom card | Live speed graph, active count and current speed limit. |
| Status bar | Queue state, speed, remaining size and time, session and lifetime totals. |

The window title bar, tray icon and taskbar button also reflect state (taskbar progress while downloading; tray
notifications when something finishes).

### Adding links

| Method | Notes |
|---|---|
| **Add links** dialog (`Ctrl+N`) | Paste text, set package name, folder, priority, archive password, referer/cookies/comment. Options: skip the Link Grabber, start immediately, extract after download, scan web pages. |
| **Clipboard monitor** | Offers links you copy *if they look like downloads* (known file extensions, `.m3u8`, `.torrent`, magnet links, FTP). Plain web page links are ignored. Links Fetchly copies itself are ignored. |
| **Magnet links and `.torrent` files** | Paste a `magnet:?xt=…` link or a link to a `.torrent`, or attach a local `.torrent` file (Add dialog → *Import file…*, drag & drop, or open it from the command line). |
| **Drag & drop** | Drop text/links, or `.torrent`, `.txt`, `.html`, `.crawljob`, `.metalink`, `.url` files onto the window. |
| **Import file…** | In the Add dialog. |
| **Command line / second launch** | `Fetchly.exe <url-or-file>...` hands the links to the running instance. `--minimized` starts in the tray. |
| **Click'n'Load** | Browser add-ons and sites can post links to `127.0.0.1:9666`. They always go to Link Grabber. |
| **Local JSON API** | Optional, token protected. |
| **Folder watch** | `*.crawljob` files dropped into a watched folder are imported. |

### Working with the queue

- **Start / Stop** control the whole queue. Stopping keeps all progress.
- **Force start** runs a link immediately, ignoring the concurrency limit and a stopped queue.
- **Stop queue after this download** is a per-link toggle in the context menu.
- **Retry failed** requeues everything that failed or went offline.
- Each link can be **enabled/disabled**, given one of five **priorities**, **renamed**, given a **checksum**, given its own
  **speed limit**, **moved** within or between packages, **reset** (download again) or **removed**
  (optionally deleting its files).
- Each package has its own **folder**, **archive passwords** and **extract after download** flag, can be renamed, moved,
  and re-extracted on demand.
- Right-click a link or a package header, or use the `⋯` button in the header.

### Keyboard

| Key | Action |
|---|---|
| `Ctrl+N` | Add links |
| `Del` | Remove selected links (Downloads and Link Grabber) |
| `Space` | Start / stop the selected links |
| `Enter` | Open the finished file (Downloads) / add selection to downloads (Link Grabber) |
| Double-click | Open finished file, or start/stop the link |
| `Ctrl+Enter` | Confirm the Add links dialog |

---

## Features in detail

### Download engine

**Multi-connection HTTP/HTTPS**
- Before downloading, Fetchly probes the URL with `Range: bytes=0-0` to learn size, range support, `ETag`,
  `Last-Modified`, content type and file name.
- If ranges are supported and the file is large enough, it is split into up to *N* parts (default 8, max 32, parts are
  never smaller than the configured minimum, default 1 MB). Each part uses its own HTTP/1.1 connection, deliberately —
  HTTP/2 would multiplex them over a single TCP connection and defeat the purpose.
- **Dynamic re-segmentation:** when a connection finishes its part, it steals the back half of the largest remaining part
  rather than going idle, so all connections stay busy until the very end.
- Data is written straight into a pre-allocated `name.part` file at the correct offsets; the file is renamed only when the
  size check passes.
- Servers without range support, or with unknown length (chunked), fall back to a single connection.
- If a server answers a ranged request with the whole file, Fetchly detects it and restarts in single-connection mode.

**Resume and integrity**
- Progress is stored in `name.part.fstate` (written atomically, flushed to disk first), so downloads survive app exits,
  crashes and power loss.
- On resume the remote file is re-validated (size, `ETag`, `Last-Modified`, and `If-Range` on every request). If the file
  really changed, the download restarts cleanly. If the server merely stops confirming range support for a moment, the
  partial data is **kept** and the download is retried.
- Disk space is checked before the transfer; disk-full and access-denied are reported as errors rather than retried.
- Optional checksum verification (MD5, SHA-1, SHA-256, SHA-512, CRC-32); a mismatch marks the link failed.

**Resilience**
- Per-connection retries with exponential back-off, then automatic whole-download retries (default 3, 15 s apart).
- Read timeouts, connect timeouts, dropped connections, 5xx/429 responses are retried; 401/403/404/410 and similar are not.
- 404/410 mark a link **Offline**.
- Redirects are followed by Fetchly itself: same-host redirects keep your login/cookies; cross-host redirects drop
  `Authorization`, `Cookie` and custom headers.

**File naming and placement**
- Names come from `Content-Disposition` (plain, quoted, RFC 5987 `filename*=`, MIME encoded-word) or the URL.
- Remote-supplied names are sanitised: directory parts stripped, illegal and reserved Windows names fixed, length capped.
- If a file already exists you choose: rename the new one (`name (1).ext`), overwrite, or skip.

**HLS streams (`.m3u8`)**
- VOD playlists only. Picks the highest-bandwidth variant, downloads segments in parallel, decrypts **AES-128**, supports
  fMP4 init maps and byte-range segments, concatenates to a single `.ts` (or `.mp4` for fMP4) and can resume.
- Live streams, SAMPLE-AES and DRM are rejected with a clear message.

**FTP / FTPS**
- Single connection with resume (`REST`), `SIZE` check, credentials from the URL or Accounts. `ftps://` uses explicit TLS.

**Speed control**
- Global limit, per-link limit, and time-window limits (Scheduler). One shared token-bucket limiter covers all
  connections of all downloads.

**Network**
- System proxy, no proxy, or a custom HTTP/HTTPS or SOCKS5 proxy with login.
- Configurable user agent, per-link referer, cookies and extra headers, Basic authentication.

### Link Grabber

- Every added link is probed (name, size, resumable?) with up to 8 checks in parallel; offline links are flagged, not
  silently dropped.
- **Web page analysis:** if a link is an HTML page, Fetchly scans it for downloadable files (`<a href>` to known file
  types, `<video>/<audio>/<source>`, `og:video`, raw `.mp4/.m3u8/...` URLs in scripts). Images in `<img>` tags are
  deliberately ignored (icons and thumbnails). The package is named after the page title. If a page has no files, the page
  itself is added.
- **Packaging:** related files are grouped automatically — archive volumes (`name.part1.rar`, `name.r00`, `name.7z.001`,
  `name.z01`), files with the same base name, or everything found on one page. Duplicates are skipped.
- **Link filters:** *exclude* rules drop matching links; *include only* rules act as a whitelist.
- **Packagizer rules:** change how matching links are handled — package name, folder, priority, enabled, auto-start,
  extract, archive password, connection count, comment. Folder and name accept tokens
  `{host} {date} {category} {ext} {package}`.
- Rule conditions work on file name, URL, host, extension, size (`10MB`, `500KB`), file category, availability and source
  page, with *contains / equals / starts / ends / regex / greater / less* operators, combined with AND or OR.
- URLs containing `user:password@` are cleaned and the login is stored with the link (password encrypted).

### Torrents

Magnet links and `.torrent` files are first-class links: they go through the Link Grabber, appear in the download list
with progress, speed, peers and a connection map, honour the global speed limit and the queue, and are *seeded* afterwards
according to rules you control.

- **Engine:** [MonoTorrent](https://github.com/alanmcgovern/monotorrent) (BitTorrent v1/v2, magnet metadata exchange, DHT, peer
  exchange, local peer discovery, UPnP/NAT-PMP port forwarding, protocol encryption, web seeds, fast resume). It is started
  lazily with your first torrent, so nothing listens on a port until you use torrents. Windows Firewall will ask for
  permission the first time.
- **Seeding rules** (Settings → Torrents, overridable per torrent via right-click → *Seeding rules…*):
  - *Do not seed*, *until share ratio* (e.g. 1.0), *for a seeding time* (minutes), *ratio OR time*, *ratio AND time*, or
    *seed forever*.
  - Ratio = uploaded ÷ torrent size, summed over all sessions; seeding time only counts while Fetchly is actually seeding
    (restarts and sleep do not count). Both survive restarts.
  - Seeding continues in the background **without occupying a download slot** and does not keep the queue from finishing
    (so *shut down when finished* is not blocked by seeding). The link shows *Finished – seeding ↑ speed · ratio*.
  - Stop/start seeding per torrent; *Continue seeding when Fetchly starts* resumes unfinished goals; *Remove from the list when
    seeding is done* keeps the files and tidies the list.
- **File selection:** right-click → *Choose files to download…* lists the files in the torrent with sizes; unticked files are
  skipped and not counted in the progress.
- **Speed and connections:** separate torrent download/upload limits (on top of the global limit), max connections overall and
  per torrent, upload slots per torrent.
- **Privacy and network:** listening port (or random), **bind to a specific network address** (pin torrent traffic to a VPN
  adapter), DHT / PEX / local discovery switches (automatically ignored for *private* torrents), encryption
  *prefer / require / disable*, extra trackers for public torrents, and extra peers (`host:port`) for seedboxes or private
  swarms.
- **Resume:** pieces are verified on start, existing partial data is reused, and the engine's fast-resume data is kept so large
  torrents restart quickly. Metadata of magnet links is stored, so they resume without the original source.
- **Storage:** single-file torrents are saved straight into the package folder; multi-file torrents create their own folder
  named after the torrent. *Reset* deletes the downloaded data and resume files of a torrent; *Delete files from disk* does too.

### Download list

- **Packages** with folder, passwords, extract flag, ordering controls. Links can move between packages.
- **Priorities:** Highest, High, Normal, Low, Lowest. Equal priorities keep list order.
- **Limits:** simultaneous downloads (default 3) and optional per-host limit.
- **Live details:** connection map for the selected link showing each part's progress.
- **Scheduler:** two kinds of rule, each with weekdays and a time window (overnight windows supported):
  - *Downloads allowed* — if any such rule exists, the queue only runs inside the windows. Running downloads pause when
    a window closes and resume when it opens.
  - *Speed limit* — caps speed while active.
- **After the queue finishes:** do nothing, close Fetchly, sleep, hibernate or shut down. Power actions show a 30-second
  cancellable countdown.

### Post-processing

- When all enabled links of a package are done, archives are extracted automatically (can be switched off globally or per
  package). Supported by the library: ZIP, RAR (multi-part), 7z, TAR, GZ, BZ2, XZ. Numbered split volumes
  (`.001`, `.002`, …) are joined first.
- Passwords: package list first, then the global list. Wrong passwords leave an error; extraction can be retried from the
  package menu.
- Entries that would escape the target folder (zip-slip) are skipped.
- Options: delete archives afterwards, extract into a sub-folder named after the archive.

### Accounts

- Logins per site (`example.com` also matches `sub.example.com`), used automatically for HTTP and FTP downloads and for
  link checks. Passwords are encrypted with Windows DPAPI for your user account.

### Interface

- Dark, Light or follow-Windows theme; 8 accent colors; Segoe Fluent icons; grouped package view with expand/collapse;
  speed graph; toast messages; dark title bar; per-monitor DPI aware; taskbar progress; tray icon; single-instance.
- Options: minimize to tray, keep running in tray when the window is closed, confirm exit during downloads, start with
  Windows (starts minimized).

---

## Settings reference

| Category | Contains |
|---|---|
| **Downloads** | Default folder, one folder per package, simultaneous downloads (1–20), connections per download (1–32), per-host limit, minimum part size, global speed limit, file-exists policy, automatic retries and delay, verify checksums, keep server file date, start on launch, skip Link Grabber, start right after adding, scan web pages, after-queue action. |
| **Connection** | Proxy (system/none/custom, HTTP or SOCKS5, login), user agent, connect and read timeouts, reconnect attempts per connection. |
| **Torrents** | Seeding goal (ratio / time / both / either / never / forever), resume and auto-remove options, download and upload limits, connection limits, upload slots, listening port, bind address, port forwarding, DHT, PEX, local discovery, encryption, extra trackers, extra peers. |
| **Behavior** | Clipboard monitor, notifications, minimize/close to tray, confirm exit, start with Windows. |
| **Accounts** | Site logins. |
| **Link filters** | Exclude / include-only rules. |
| **Packagizer** | Rules that set package, folder, priority and more. |
| **Scheduler** | Time-window rules. |
| **Extraction** | Auto-extract, delete archives, sub-folder, global password list. |
| **Integration** | Click'n'Load (port), local API (port, token), watched folders. |
| **Appearance** | Theme and accent color. |
| **About** | Version, open data folder, open log folder. |

Defaults worth knowing: 3 simultaneous downloads, 8 connections each, one sub-folder per package, rename on conflict,
3 automatic retries, Link Grabber review step on, clipboard monitor on, Click'n'Load on (port 9666), local API off.
Torrents: port 6881, DHT/PEX/local discovery/port forwarding on, encryption preferred, seed until ratio 1.0 or 2 hours,
no speed limits.

---

## Integration: browser, scripts, folder watch

### Click'n'Load (port 9666, loopback only)

Compatible with the standard Click'n'Load protocol used by many download sites and browser add-ons:

| Request | Behavior |
|---|---|
| `GET /flash`, `GET /` | Returns `JDownloader` (detection) |
| `GET /jdcheck.js` | Returns the detection script some sites look for |
| `POST /flash/add` | Form fields `urls`, `package`, `passwords`, `source` |
| `POST /flash/addcrypted2` | AES-encrypted link list (`jk`, `crypted`, …), decrypted locally |
| `POST /flash/addcrypted` | Returns an error (DLC containers are not supported) |

Links always land in **Link Grabber**; an `autostart` flag from a website is ignored on purpose, because any web page can
post to a local port. Requests whose `Host` header is not a loopback address are rejected (DNS-rebinding protection).

### Local JSON API (off by default; port 9667)

Enable it in *Settings → Integration*. Authenticate with `X-Fetchly-Token: <token>` or `Authorization: Bearer <token>`.

```powershell
$h = @{ 'X-Fetchly-Token' = '<your token>' }
Invoke-RestMethod http://127.0.0.1:9667/api/status -Headers $h
Invoke-RestMethod http://127.0.0.1:9667/api/add -Method Post -Headers $h -ContentType application/json `
  -Body '{"urls":["https://example.com/a.zip"],"package":"Demo","start":true}'
Invoke-RestMethod http://127.0.0.1:9667/api/start -Method Post -Headers $h
Invoke-RestMethod http://127.0.0.1:9667/api/stop  -Method Post -Headers $h
```

`/api/add` accepts `urls` (array), `text`, `package`, `folder`, `referer` and `start` (true = skip the grabber and start).
Since this endpoint requires the token, `start` is honoured here.

### Folder watch

Enable *Watched folders* and add a folder. Any `*.crawljob` file placed there is imported and renamed to
`*.crawljob.added`. Both JSON (array or object) and the older `key=value` / `->NEW ENTRY<-` format are understood.
Recognised fields: `text`, `packageName`, `downloadFolder`, `autoStart`, `forcedStart`, `enabled`, `priority`, `comment`,
`extractAfterDownload`, `extractPasswords`, `deepAnalyseEnabled`.

```json
[{ "text": "https://example.com/a.zip\nhttps://example.com/b.zip",
   "packageName": "My files", "autoStart": "TRUE", "priority": "HIGH" }]
```

---

## Data, privacy and security

**Where data lives** (`%AppData%\Fetchly`, or `.\data` in portable mode)

| File | Content |
|---|---|
| `settings.json` | All settings, rules and schedules |
| `downloads.json` | The download list |
| `accounts.json` | Site logins (passwords DPAPI-encrypted) |
| `history.json` | Finished downloads (last 5000) |
| `logs\fetchly-YYYYMMDD.log` | Daily log |

Next to every unfinished download: `name.part` (data) and `name.part.fstate` (progress). Settings and lists are written
atomically with a `.bak` copy.

**Security measures**
- Passwords (accounts, proxy, per-link logins) are encrypted with DPAPI for the current Windows user. Note that
  `Cookie` values and custom headers you type for a link are stored as plain text in `downloads.json`.
- Credentials, cookies and custom headers are only sent to the host they were meant for, including across redirects and in
  HLS playlists.
- File names from servers and entries inside archives cannot write outside the target folder.
- The Click'n'Load and API servers listen on `127.0.0.1` only, check the `Host` header, and the API requires a token
  (compared in constant time).
- Certificate validation is never disabled.
- Fetchly sends no telemetry and makes no network requests except for the links you add.

---

## Comparison with JDownloader 2

| Capability | JDownloader 2 | Fetchly |
|---|---|---|
| Multi-connection downloads, resume | Yes | **Yes** (dynamic re-segmentation) |
| Link Grabber with online check, packaging | Yes | **Yes** |
| Filters and Packagizer rules | Yes | **Yes** |
| Clipboard monitor, Click'n'Load, folder watch (`.crawljob`) | Yes | **Yes** |
| Archive auto-extraction with passwords | Yes | **Yes** (library-based) |
| Scheduler, speed limits, shutdown/sleep after queue | Yes | **Yes** |
| HLS, FTP | Yes | **Yes** |
| BitTorrent (magnet, `.torrent`, seeding rules) | Via extensions only | **Built in** |
| Proxy support | Yes | **Yes** (system / HTTP / SOCKS5) |
| Account manager | Yes (hoster accounts) | Site logins (HTTP/FTP auth) only |
| Site-specific hoster/crawler plugins (~1000), captcha handling, premium-hoster APIs | Yes | **No** |
| YouTube / social-media extraction | Yes | **No** (would need yt-dlp-style extractors) |
| DLC containers | Yes | **No** |
| Router reconnect | Yes | **No** |
| My.JDownloader remote control / mobile apps | Yes | **No** (local JSON API only) |
| Event Scripter, extensions | Yes | **No** |
| Auto-update, many UI languages | Yes | **No** (English only) |
| Modern Windows 11-style UI, dark/light, accent colors | Java Swing themes | **Yes** |

Fetchly is a strong choice for direct links, web pages with files, HLS, FTP and torrents. If you rely on file-hosting sites that need
plugins or captchas, JDownloader remains the better tool.

---

## Known limitations

- **FTPS** (explicit TLS) is implemented but was not tested against a TLS FTP server. Without `SIZE` support on the server,
  an FTP transfer that is cut off cleanly cannot be distinguished from a finished one.
- **Archive formats:** ZIP and numbered split volumes are covered by tests. RAR, 7z and TAR go through SharpCompress and
  were not exercised here. Split ZIP (`.z01`) volumes are not supported.
- **HLS:** VOD only; no live streams, SAMPLE-AES or DRM; the best variant is always chosen (separate audio renditions are not
  merged).
- **Tray, clipboard monitor, power actions, start-with-Windows** are implemented but were not part of the automated tests.
- **Torrents:** the engine is MonoTorrent. Real-internet behaviour (trackers, DHT, NAT traversal, private trackers) could not be tested here - the automated tests use a local swarm over loopback. Rate limits are applied to the engine but loopback peers are not throttled, so limits were checked at the engine settings level only. Torrents do not use the proxy settings. Choosing files is only possible for torrents that are not finished yet. No sequential/streaming mode, no per-torrent trackers editor, no RSS.
- Links are otherwise plain URL downloads: no site-specific extraction.
- Clipboard-triggered batches report "already in your list" if you copy a link that is already queued.
- `Cookie` and header values typed for a link are not encrypted on disk (see above).
- A `.crawljob` can set its own download folder; only watch folders you trust.
- Windows only (WPF).

---

## Building, testing, publishing

Requirements: **.NET 8 SDK**, Windows 10/11.

```powershell
dotnet build Fetchly.sln -c Release
dotnet run --project src/Fetchly.App
dotnet test                                    # 143 tests, ~1 min (runs serially: they share app folders)

.\publish.ps1                                  # dist\Fetchly\Fetchly.exe        (needs .NET 8 Desktop Runtime, ~3 MB)
.\publish.ps1 -Mode self                       # dist\Fetchly-standalone\Fetchly.exe (single file, no runtime)
```

**What the tests cover**

| Area | Examples |
|---|---|
| Engine | multi-connection correctness, work stealing, no-range servers, chunked/unknown length, empty files, retries after dropped connections, stop/resume, remote file changed, redirects, auth, speed limiting, disk cleanup, file-exists policies, malicious file names |
| Protocols | FTP (login, missing file, resume) against a fake FTP server; HLS master/media playlists, AES-128, live-stream rejection, resume |
| Manager | concurrency and per-host limits, priorities, retries and give-up, offline handling, stop/start, schedules (including closing a window mid-download), checksums, extraction after completion, persistence, rename/reset/remove |
| Link Grabber | probing, duplicate/offline detection, packaging, page crawling, filters, Packagizer, confirm/merge, credentials in URLs, folder watch |
| Remote | Click'n'Load over a real socket (including rebinding protection and ignoring autostart), API token handling, crawljob parsing |
| Torrents | local loopback swarm: .torrent and magnet downloads (metadata fetched from a peer), multi-file selection, seeding until ratio / time goal, stop while seeding, resume from partial data, seed-only restarts, missing-file detection, manager integration (seeding does not hold a slot or block the queue), reset deleting data, grabber handling of magnets / `.torrent` URLs / local files / duplicates, seed-goal policy table |
| Storage & parsing | settings/accounts/list round-trips, URL extraction, `Content-Disposition`, file-name sanitising, schedule windows, rules |

The test servers use a loopback `HttpListener`/`TcpListener`; nothing leaves your machine.

**Tip for UI work:** a Debug build writes WPF binding errors to the log.

---

## Architecture

```
Fetchly.sln
├─ src/Fetchly.Core/                 (net8.0, no UI dependencies)
│  ├─ Engine/       HttpDownloadJob · HlsDownloadJob · FtpDownloadJob · TorrentDownloadJob · DownloadJob (shared helpers)
│  ├─ Torrent/      TorrentService (shared engine) · TorrentLinks (magnet / .torrent helpers) · TorrentSeedPolicy
│  ├─ Manager/      DownloadManager (scheduler, retries, limits, persistence) · PostProcessing (hashing, extraction)
│  ├─ Linking/      LinkGrabber · LinkParser · ArchiveNaming · crawljob import
│  ├─ Network/      HttpClientProvider · SafeRedirectHandler · RateLimiter · HttpProber · Content-Disposition parser
│  ├─ Models/       DownloadItem · DownloadPackage · PackageList (thread-safe list + JSON persistence)
│  ├─ Settings/     AppSettings · SettingsStore · rules · schedules
│  ├─ Accounts/     AccountManager (DPAPI)
│  ├─ Remote/       MiniHttpServer · Click'n'Load · JSON API · FolderWatcher
│  └─ Infrastructure/  logging, paths, atomic file writes, formatting, file-name safety
├─ src/Fetchly.App/                  (net8.0-windows, WPF)
│  ├─ Themes/       Dark · Light · accent · control styles (hand-written templates)
│  ├─ Views/        Downloads · Grabber · History · Log · Settings · dialogs and editors
│  ├─ Controls/     SegmentBar · SpeedGraph · SettingRow · value converters
│  └─ Services/     tray, clipboard monitor, single instance, theme, power, startup registration
├─ tests/Fetchly.Tests/              xUnit, local HTTP/FTP servers
├─ tools/DemoServer/                 local file server for demos
└─ tools/TorrentSeeder/              local seeder (creates a payload + .torrent, seeds on 127.0.0.1) for trying torrents offline
```

**Engine in one paragraph.** `DownloadManager` owns a `PackageList` and a 250 ms scheduler tick. Each tick enforces limits,
starts queued links as jobs (`HttpDownloadJob`, `HlsDownloadJob`, `FtpDownloadJob` or `TorrentDownloadJob`), updates speed/ETA from the jobs'
byte counters, applies schedule windows and saves state when dirty. `HttpDownloadJob` plans segments, runs one worker per
connection, lets idle workers steal work from the largest remaining segment, writes with `RandomAccess` at absolute
offsets, and persists segment progress for resume. When a job completes, hash verification and extraction run before the
queue is considered finished.

**UI binding model.** The list is exposed as a flat `FlatItems` collection that the WPF `DataGrid` groups by package.
Structure changes rebuild it in one coalesced step on the UI thread; per-item progress uses ordinary property change
notifications.

---

## Troubleshooting

| Symptom | Try |
|---|---|
| App doesn't start | Install the .NET 8 **Desktop** Runtime, or use the standalone build. |
| Link shows *Error* in Link Grabber | Hover the Availability cell for the reason (timeout, TLS, 403…). The link can still be downloaded; use **Recheck** after fixing proxy/credentials. |
| Everything is slow | Check the speed limit, the per-host limit, and whether a *speed limit* schedule is active (status bar shows the current limit). |
| Queue shows "Waiting for schedule" | A *downloads allowed* rule exists and the current time is outside its window. |
| Download keeps failing with 403/401 | Add an account for the site, or set the referer/cookies in the Add links dialog (Advanced). |
| Extraction failed | Add the archive password (package menu → *Archive passwords…* or Settings → Extraction), then *Extract now*. |
| Click'n'Load not working | *Settings → Integration* shows whether the port is in use. Change the port or close the other program (JDownloader uses 9666 too). |
| Where are the details? | *Log* page, or `%AppData%\Fetchly\logs`. Include these when reporting a problem. |
| Reset everything | Close Fetchly and delete `%AppData%\Fetchly` (or the `data` folder in portable mode). |
