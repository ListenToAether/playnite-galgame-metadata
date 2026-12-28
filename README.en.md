<p align="center"><a href="./README.md">简体中文</a> | <b>English</b></p>

# Galgame metadata providers for Playnite (5 plugins)

<p align="center"><a href="https://github.com/ListenToAether/playnite-galgame-metadata/releases/latest"><b>⬇ Go to the latest download page (.pext packages - just drag & drop into Playnite)</b></a></p>

Five Playnite **metadata provider** plugins that pull data from sites which currently have **no Playnite plugin at all**:

| Plugin | Site | Plugin ID | Folder | DLL |
| --- | --- | --- | --- | --- |
| Ymgal Metadata Provider | https://www.ymgal.games/ | `YmgalMetadata_2460c7c5-5f79-4ebe-826d-cba2084e2464` | same name | `YmgalMetadata.dll` |
| Kungal Metadata Provider | https://www.kungal.com/ | `KungalMetadata_664139ab-88b1-4be5-869e-592b81e21df6` | same name | `KungalMetadata.dll` |
| Hikarinagi Metadata Provider | https://www.hikarinagi.org/ | `HikarinagiMetadata_57db3d17-7ad1-4f98-83b3-bcffb08ef8d2` | same name | `HikarinagiMetadata.dll` |
| Shionlib Metadata Provider | https://shionlib.com/ | `ShionlibMetadata_e882fba8-217a-4fcd-a400-b53b3392a734` | same name | `ShionlibMetadata.dll` |
| TouchGAL Metadata Provider | https://www.touchgal.ink/ | `TouchgalMetadata_af145bc3-1883-4933-a1d7-d5124de2cccd` | same name | `TouchgalMetadata.dll` |

- Target framework: .NET Framework 4.6.2 (same as Playnite 10.51). No third-party DLLs; each plugin is standalone and can be enabled or disabled on its own.
- Current version **v1.1** (target SDK Playnite 6.15.0, Playnite 10.x compatible). v1.1 is a security and engineering hardening release on top of the v1.0 stable release: it fixes missing image-download SSRF host checks, plaintext-token CLI parameters and the `releases/` wipe risk in the publish scripts, and cmd.exe escaping failures in the installer. v1.0 already fixed fuzzy-match drift, link-ID hijacking, platform mapping loss, broken VNDB links, NSFW toggle bypasses, rate-limit retry storms, silent timeouts, settings Cancel not reverting and picker memory bloat. See [docs/release-notes-v1.1.md](docs/release-notes-v1.1.md) (Chinese) for full details. Tested on Playnite 10.51.0.23209: all five load together without errors, the four sources that need no token scrape fine, TouchGAL needs your own API token. The settings view and the manual selection window are dark-themed and available in **Chinese and English**.

## Installation

**Option 1: Drag & drop the `.pext` into Playnite (recommended)**

1. Open the **latest download page**: [Latest GitHub Release](https://github.com/ListenToAether/playnite-galgame-metadata/releases/latest) and download the five `.pext` files below (or only the ones you need).
2. **Drag the `.pext` file(s) directly onto your Playnite desktop window and release** — Playnite will recognize the add-on and show an install prompt; click confirm to install.
   - Alternatively use the menu: Playnite → **Add-ons** → **Install add-on from file** → pick the `.pext` file.
3. Restart Playnite when prompted; the sources appear under **Settings → Metadata → Sources**.
**Option 2: copy by hand**

Copy the whole `dist\<PluginName>_<Guid>\` folder into `%APPDATA%\Playnite\Extensions\` and restart Playnite.

> Close Playnite completely before overwriting: the DLLs are locked while it runs.

**Option 3: one-click script (upgrading from a source checkout)**

Quit any running game, then double-click `tools\install-and-restart.cmd`. It first verifies all five plugin folders exist, gracefully closes Playnite Desktop/Fullscreen (up to 15s, no forced kill), atomically swaps the extension folders with automatic rollback on failure, and starts Playnite again from its detected install location.

## Using it in Playnite

1. Select a game → right click → **Edit…** → **Metadata** tab → **Download metadata**.
2. In the metadata window tick the sources you want (Ymgal / Kungal / Hikarinagi / Shionlib / TouchGAL), choose the fields, and confirm.
3. Each source opens a **selection window**: pick the right entry on the left, click one of the site's background images on the right (the first one is preselected), then press **Use this entry**. Press **Skip this source** to ignore that source for this download.
4. You can also make them the default sources under **Settings → Metadata**.

The plugins hand these fields to Playnite: name, genres, release date, developers, publishers, tags, description, links, community score, cover, background, age rating, platforms and features.

## Manual match confirmation and background picker

This is the VNDB Nexus style workflow. It is on by default ("Confirm the match and pick a background image on every download"):

- **Window**: dark theme (`#1B1C1F` background, custom title bar, draggable and resizable), 1000×700, independent of the Playnite theme.

| Hikarinagi (searching "月姬" / Tsukihime: 4 backgrounds) | Kungal (searching "月姬" / Tsukihime: 10 backgrounds) |
| --- | --- |
| ![Hikarinagi picker](docs/picker-dark-hikarinagi.png) | ![Kungal picker](docs/picker-dark-kungal.png) |


- **Left list**: every result the site returned for the game name (cover thumbnail, title, subtitle, developer/year, and the match score against your game name). The best match is preselected.
- **Right side**: after a candidate is selected the plugin loads its details and lays out **all background images** (banner plus every screenshot, usually 1920×1080). Click one to select it (thick blue border) and Playnite's "Background image" field uses that file; untick "Download background image" to skip backgrounds entirely and keep only text and cover.
  - How many images per site: Kungal has the most (`include=screenshots` returns the whole CG set, e.g. 25 for *Senren * Banka*), Hikarinagi and Shionlib return around 5, TouchGAL and Ymgal have no background screenshots (their APIs only return one cover image, so background stays empty). TouchGAL search returns only names and IDs, so the left-list cover and developer/year are filled in automatically once you select a candidate and its details load.
  - Note: in Playnite's **Download metadata** dialog you must tick the **Background image** field, otherwise Playnite never asks the plugin for it and your choice is not stored.
- **Skip this source**: nothing is written for that source and no error is raised.
- If the game's **Links** already contain the site page, the plugin matches by ID, puts that entry first and preselects it — but the window still opens so you can confirm (since v0.4; older builds skipped the window when a link matched).
- Playnite's **background metadata update** never opens the window; it always uses automatic matching.
- **Description line breaks**: newlines from the site are converted to HTML `<br>` before they reach Playnite (Playnite renders the description as HTML, plain newlines collapse into one paragraph). If you see `<br>` tags while editing the field, that is the stored form; it renders as a line break.

## Plugin settings (Settings → Extensions → select a plugin → Settings)

| Setting | Default | Meaning |
| --- | --- | --- |
| Language | 中文 | Language of the plugin UI: Chinese or English. The window is rebuilt immediately when you switch. |
| Title language | Use Chinese when available | Use the Chinese title when the site has one; "Use original title" always keeps the original |
| Description language | Use Chinese when available | Same, for the description |
| Include adult (R18) works in search results | On | Enforced across sources (Ymgal/Kungal/Hikarinagi also reject direct R18 detail fetches when off; Shionlib keeps text data but only safe cover art; Kungal requires it to find R18 works) |
| Download cover image | On | The plugin downloads the image into memory first (avoids hotlink blocking) and falls back to handing Playnite a URL |
| Download background image | On | Sites with a banner/screenshots return 1920×1080 images; the picker lets you choose which one |
| Confirm the match and pick a background image on every download | On | Turn off to go back to fully automatic matching (no window) |
| Maximum number of tags (0 = unlimited) | 0 | 0 means unlimited; non-zero values range 1–100 |
| Accept the closest result when nothing matches exactly | Off | When off, matches scoring below 0.85 during detail-title confirmation raise an error instead of writing a wrong match; when on, the highest-scoring candidate from detail confirmation is used |

## Matching rules and tips

- By default the **game name** is searched on the site, then a similarity score (character bigrams for Chinese/Japanese, plus containment) picks the best hit as the preselected candidate. Very high title similarity (>=0.88) is used directly; otherwise the plugin fetches up to 3 candidates' details and checks every title and alias (original, Chinese, aliases). It only uses one when the score is >=0.85, and never accepts a lone weak search result just because only one came back.
- With manual confirmation enabled, the automatic matcher only decides which candidate is preselected; you make the final call with **Use this entry**.
- **Recommended**: add the game's page on the site to the game's **Links** in Playnite. Later downloads then match by ID, put that entry first and preselect it, so it cannot drift to another entry (the window still opens for confirmation):

| Site | Link format to paste |
| --- | --- |
| Ymgal | `https://www.ymgal.games/ga22374` |
| Kungal | `https://www.kungal.com/galgame/15` |
| Hikarinagi | `https://www.hikarinagi.org/galgames/780` |
| Shionlib | `https://shionlib.com/zh/game/708` |
| TouchGAL | `https://www.touchgal.ink/<8-char uniqueId>` (e.g. `https://www.touchgal.ink/a555829b`; legacy `/galgame/<ID>` and `.com`/`.pro` hosts also recognized) |

- When a search fails or no confident match exists, Playnite shows an error notification in the lower right corner (background updates only write to the log).

## TouchGAL specifics

TouchGAL's website and web API sit behind a Cloudflare challenge, so plain HTTP requests get 403 (curl, cookie replay and headless browsers all fail). This plugin therefore uses the **official developer API**: `https://developer.touchgal.com/api/v1`.

You need your own API token:

1. Open <https://developer.touchgal.com>, sign up/log in and create a token.
2. In Playnite: **Settings → Extensions → TouchGAL Metadata Provider → Settings**, paste the token into **TouchGAL API token** (masked) and click OK/Save to persist it; Cancel leaves the saved token untouched.
3. The token is stored in plain text in Playnite's local plugin config folder (`ExtensionsData\af145bc3-…\config.json`); do not share that file or your whole profile. It is only ever sent to `developer.touchgal.com` with scrape requests and never written to logs, game data or other services.

Without a token that source explains what to do instead of failing silently; the other four sources need no account at all. Note: `developer.touchgal.com` is behind Cloudflare and may be unreachable on some networks without a system proxy; the plugin uses the Windows system proxy automatically and shows a network/proxy hint when connection fails.

**TouchGAL has no screenshots and no PV**: its official API returns a single AVIF portrait cover per game (771×1080), which the plugin uses as the cover and leaves the background empty. The screenshots and the PV section on the website live behind a Cloudflare-protected endpoint that the plugin cannot reach. That cover is AVIF, so Windows needs the free **AV1 Video Extension** from the Microsoft Store to display it; without the extension the plugin skips the image instead of showing an empty frame.

## Field coverage per site

| Field | Ymgal | Kungal | Hikarinagi | Shionlib | TouchGAL |
| --- | --- | --- | --- | --- | --- |
| Chinese title | ✅ | ✅ | ✅ | ✅ | ✅ |
| Description (Chinese) | ✅ | ✅ | ✅ | ✅ | ✅ |
| Developers | ✅ | ✅ | ✅ | ✅ | ✅ |
| Publishers | ✅ | ✅ | ✅ | ✅ (split by role) | ❌ (no separate role in API) |
| Tags | ✅ (staff credits, names only) | ✅ | ✅ | ✅ | ✅ |
| Score | ❌ | ✅ (by source priority, scaled to 100) | ❌ (no aggregate) | ❌ | ✅ |
| Cover | ✅ | ✅ | ✅ | ✅ (R18 covers need "Include adult works") | ✅ |
| Background / screenshots | ❌ | ✅ banner + full CG set (~25) | ✅ screenshots | ✅ screenshots | ❌ (single cover only from API; background left empty) |
| Age rating | ✅ (R18 flag) | ✅ | ✅ (inferred from covers/R18 tags) | partial | partial (inferred from tags/type) |
| Platforms | ✅ (releases) | ✅ | ✅ | ✅ | ✅ |
| Extra links | official site, Steam, … | VNDB/Bangumi/Steam/DLsite/EGS, … | official site/Steam/VNDB/Bangumi, … | VNDB/Bangumi/Hikarinagi + stores | official site |

Links are capped at 12, deduplicated and ordered as "this site → VNDB → Bangumi → Steam → official site → stores". Only http/https webpage URLs are kept (unsafe schemes and archive download links like `.7z`/`.zip` are excluded).


## Known limitations

- **Ymgal**: tags are the names credited in the site's STAFF card (script, art, character design, music, songs) - names only, without the job prefix; the site itself has no work tags, no community score and no screenshots/backgrounds, only a main cover; the publisher comes from the site's publisher entries and is empty for some works.
- **Kungal**: search requires "Include adult (R18) works", otherwise the site filters R18 works out.
- **Hikarinagi**: no aggregate score, so the community score field stays empty; the age rating is inferred from cover flags and R18 tags and may be wrong for a few works.
- **Shionlib**: no community score; developers vs publishers/localizers are split by role (publishers empty only when the entry has no such role); as a guest the R18 cover is blurred unless "Include adult works" is on; searches include entries without downloadable resources.
- **TouchGAL**: requires your own API token and network access to `developer.touchgal.com` (Cloudflare; use a system proxy if your network blocks direct access); its API returns only one cover image with no screenshots/backgrounds; left-list covers and developers in the picker fill in once a candidate's details load.
- **Matching by title**: when the game name differs a lot from the site title (all-English names, romanisation, very long subtitles) matching can fail or pick the wrong entry. The reliable fix is to put the site page into the game's **Links**; the plugin then matches by ID (the window still opens for confirmation).
- **N sources = N windows**: selecting N sources opens N windows in sequence; confirm or skip each one.
- **Background updates never prompt**: Playnite's background metadata update uses automatic matching, which is less accurate than manual confirmation; for a whole library, scrape game by game.
- **Speed**: each site is throttled to respect official quotas (Kungal 2.1 s between requests for anonymous 30/min limits, TouchGAL 1.05 s for default token 60/min limits, others 0.25–0.55 s), so one game usually takes a few seconds to a dozen seconds; image downloads add time.
- **APIs may change**: all five sites rely on unofficial or semi-public endpoints; a site redesign may require a plugin update.

## Contributing

Issues and pull requests are welcome. When a site's endpoint changes, the fix is concentrated in `src\<Site>\<Site>Source.cs`.

### Local build, packaging and tests

No hardcoded machine-specific tool paths (such as `%TEMP%\galtool` or `D:\playnite`) are required anymore. `tools\common-env.ps1` auto-detects:

- **C# compiler**: local Roslyn (Visual Studio / Build Tools / dotnet SDK) first, falling back to Windows' built-in `csc.exe` (compiled in C# 5 mode);
- **Reference assemblies**: .NET Framework 4.6.2 Reference Assemblies if installed, otherwise the system .NET Framework runtime directory;
- **`Playnite.SDK.dll`**: `-PlayniteDir` / `-PlayniteSdk`, running Playnite process path, registry uninstall entries, default install folders, and finally the bundled `tools\probe\Playnite.SDK.dll`.

Common commands (run via `powershell -ExecutionPolicy Bypass -File ...`):

```powershell
.\tools\build.ps1              # Build all 5 plugins into dist (-OutputRoot to build elsewhere, -Version to set version)
.\tools\pack.ps1               # Pack .pext files (validates all 5 exist & match version, removes old .pext, excludes .pdb)
.\tools\tests\run-tests.ps1    # Deterministic offline regression suite (add -Online for live API & auto-match tests)
.\tools\build-harness.ps1      # Build Harness.exe for live CLI verification outside Playnite
.\tools\harness\Harness.exe "千恋＊万花"
# Harness reads TouchGAL's token from local Playnite config automatically (or pass --token / TOUCHGAL_API_TOKEN).
# Without a TouchGAL token it skips TouchGAL explicitly unless --only Touchgal was requested. Failures return non-zero.
.\tools\build-ui.ps1           # Build and run UiSmoke.exe: offline WPF window flow assertions by default, --online for live picker tests
```

`tools\install.ps1` supports `-CheckOnly` and atomic installs (refuses to overwrite a running Playnite unless `-Force`), and `tools\test-i18n.ps1` / `tools\test-settings-view.ps1` assert settings localization and masked token input for real.

## Acknowledgements

All metadata comes from the public APIs and public pages of the sites below. **Special thanks to these platforms for providing public APIs, data and resources** — without them this plugin would not exist.

| Site | Notes |
| --- | --- |
| [Ymgal 月幕 Galgame](https://www.ymgal.games/) | Chinese galgame database with an open `/open/archive` query API |
| [Kungal 鲲 Galgame](https://www.kungal.com/) | Galgame community and database |
| [Hikarinagi](https://www.hikarinagi.org/) | ACGN community |
| [Shionlib 书音的图书馆](https://shionlib.com/) | Galgame archive |
| [TouchGAL](https://www.touchgal.pro/) | Galgame community with an official developer API |

The structured data behind the Kungal source actually comes from the [NextMoe Catalog API](https://api.nextmoe.dev/); thanks as well for that open endpoint. Cross references found in the site data belong to:

- [VNDB](https://vndb.org/) — The Visual Novel Database
- [Bangumi 番组计划](https://bangumi.tv/) — Bangumi
- [ErogameScape](https://erogamescape.dyndns.org/) — エロゲー批評空間
- [Steam](https://store.steampowered.com/) — the largest digital game store

The field layout, fetching strategy and implementation ideas were informed by these open source projects; thanks to their authors:

- [ReinaManager](https://github.com/huoshen80/ReinaManager)
- [LunaBox](https://github.com/Saramanda9988/LunaBox)
- [NekoBox](https://github.com/doudou0611/NekoBox)

If any of the sites or projects above consider this usage inappropriate, please open an issue and the relevant code will be adjusted or removed.

## Disclaimer

- This project only reads and reformats publicly available information. It stores and indexes nothing and circumvents no access control; requests are throttled per site (0.25–2.1 s) to respect official rate-limit and fair-use quotas, and image downloads are paced with bounded concurrency.
- Data copyright belongs to the sites and rights holders; check the applicable terms yourself, and obtain permission from the site before commercial use.
- This project is not affiliated with Playnite or with any of the sites above.

## License

MIT, see [LICENSE](LICENSE).
