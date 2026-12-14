<p align="center">
  <img src="DeezSpoTag.Web/wwwroot/images/logo.svg" alt="DeezSpoTag Logo" width="640" />
</p>

# DeezSpoTag

Bridge streaming services and your local libraries with one web app. DeezSpoTag handles discovery, queueing, downloading, tagging, conversion, and organization workflows for self-hosted music stacks.

<p>
  <a href="https://github.com/Lauqnan14/DeezSpoTag/releases"><img src="https://img.shields.io/github/v/release/Lauqnan14/DeezSpoTag?include_prereleases&label=Release&logo=github&style=flat&labelColor=black" alt="Release" /></a>
  <a href="https://github.com/Lauqnan14/DeezSpoTag/actions/workflows/docker-publish.yml"><img src="https://img.shields.io/github/actions/workflow/status/Lauqnan14/DeezSpoTag/docker-publish.yml?branch=main&label=Build&logo=github&style=flat&labelColor=black" alt="Build" /></a>
  <a href="https://github.com/Lauqnan14/DeezSpoTag/pkgs/container/deezspotag"><img src="https://ghcr-badge.egpl.dev/lauqnan14/deezspotag/size?tag=prerelease&label=Image%20size" alt="Image size" /></a>
  <a href="https://github.com/Lauqnan14/DeezSpoTag/pkgs/container/deezspotag"><img src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fghcr-badge.elias.eu.org%2Fapi%2FLauqnan14%2FDeezSpoTag%2Fdeezspotag&query=%24.downloadCount&label=Pulls&color=2496ED&logo=docker&logoColor=white&style=flat&labelColor=black" alt="Image pulls" /></a>
  <a href="https://github.com/Lauqnan14/DeezSpoTag#run-with-docker-compose"><img src="https://img.shields.io/badge/Docker-Compose-2496ED?logo=docker&logoColor=white&style=flat&labelColor=black" alt="Docker Compose" /></a>
  <a href="https://github.com/Lauqnan14/DeezSpoTag#run-with-docker-compose"><img src="https://img.shields.io/badge/Linux-amd64-FCC624?logo=linux&logoColor=white&style=flat&labelColor=black" alt="Linux amd64" /></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white&style=flat&labelColor=black" alt=".NET 10" /></a>
  <a href="https://t.me/+YbvDmhuy5zQ5MTA0"><img src="https://img.shields.io/badge/Announcements-369eff?logo=telegram&logoColor=white&style=flat&labelColor=black" alt="Telegram Announcements" /></a>
</p>

Support: [GitHub Issues](https://github.com/Lauqnan14/DeezSpoTag/issues)

---

## What It Does

DeezSpoTag automates music workflows end-to-end:

1. Collects tracks/albums/playlists from supported platforms.
2. Queues downloads with quality and fallback rules.
3. Processes files with multi-platform tagging, artwork and lyrics enrichment, Essentia tagging, quality upgrades, and multi-quality queueing (both stereo + Atmos for the same track), with video download support.
4. Supports conversion/transcoding flows where configured.
5. Organizes output into your library structure.
6. Allows manual tagging and lyrics editing
7. Sync artist's avatar, background art and background information from various platforms to your preferred media server, with an optional and configurable scheduled rotation.
8. Recognize music using the intergrated Shazam by tapping on the logo 

---

<p align="center">
  <img src="Screenshots/screenshot.gif" alt="DeezSpoTag Interface Demo" />
</p>

## ⚠️ Warning

- This project is under heavy development.
- Some features are experimental and may modify music metadata.
- Do not run this on your main library without a backup.
- Most tagging platforms have been thoroughly tested with the exception of Beatport, BPM Supreme, Traxsource and Last.fm
- Enhacement run, otherwise can be considered as Library maintenance, is approximately 70% ready. Folder Uniformity is the biggest section that is still under development, and requires thorough testing.
- Manual tagging is still under heavy development.
- Soundtrack fetching requires a lot of work to reliably fetch soundtracks.
- Soulseek support has been added, but is not yet fully reliable and remains a work in progress.
- Genre Intelligence is a new, incomplete feature for rewriting genres and styles (sub-genres). Users can try it at their own risk. Its Style Construction sub-feature is being added gradually.
- Music syncing to different platforms has been added, but has not yet been tested. Use it with caution.

## Key Features

### Multi-Source Download Workflow

- Unified queueing across supported providers.
- Fallback logic for source/quality failures.
- Download path + library path separation.
- Multiple library support
- Multi-folder support for different content types.
- Browse discography from your library alongside Spotify discography and Apple Music Atmos or Tidal tracks and videos.

### Metadata, Tagging, and File Handling

- Multi-platform tagging controls.
- Genre Intelligence for rewriting genres and styles (sub-genres), with Style Construction being added gradually (experimental; use at your own risk).
- Built-in manual lyrics editor and lyrics creator.
- Essentia-based tagging support.
- Animated album artwork support.
- Naming templates and folder structure customization.
- Optional post-download conversion controls.
- Multi-lyrics (.ttml, .elrc, .lrc) support.
  
### Recommendations and Automation

- Daily music recommendations based on the music in your library.
- Weekly recommendations featuring similar artists not in your library and top songs from Spotify that are missing from your library.
- Automated playlist generation based on listening patterns.
- Music syncing to different platforms (untested; use with caution).

---

## Public Download APIs and Mornye

DeezSpoTag provides access to three public download APIs originally made available through [Mornye](https://github.com/mornyeapp/Mornye). These APIs are available from the login tabs for:

- Amazon Music
- Qobuz
- Tidal

The public APIs may occasionally require manual verification before downloads can continue. Please consider supporting Mornye and its contributors to help keep projects and services like these freely available to the public.

The original SpotiFLAC GitHub repositories have been removed. Historical acknowledgements below retain attribution for the work that informed DeezSpoTag; the current mobile project is Mornye.

## Login Requirements

Use the `Login` page to configure platform credentials.

### Deezer

- `Credentials Login`: enter your Deezer email and password.
- `ARL Login`: paste your Deezer `arl` cookie value.

### Spotify

- `Web Player Cookies`:
  - `sp_dc` is required.
  - `sp_dc` is the only Spotify web-player cookie DeezSpoTag asks you to save.
  - `User Agent` is optional (browser user agent is used if blank).
- `Spotify Connect / Blob Login`:
  - `Account Name` is required, and can be anything.
  - `Region` is optional.

- Open the Spotify login page.
- In Save Web Player Cookies, paste sp_dc.
- Leave User Agent blank unless you have a specific reason to override it.
- `Click Save Web Player Cookies`
- Wait for the success message.

- Then go to Spotify Account Credentials.
- Enter the account name you want to use.
- Optionally set region.
- Click Login.
- Open Spotify desktop app or Spotify web player.
- Transfer playback to the DeezSpoTag device in Spotify Connect.
- Wait for the blob/librespot login to complete.

### Apple Music (Active subscription is a must)

- `Wrapper Login`:
  - Apple email and password are required.
  - 2FA code is required only when prompted.
- `Token Settings`:
  - `Storefront` (for example `us`) can be set.
  - `media-user-token` cookie value can be set.
  - `media-user-token` is required for AAC-LC downloads and Apple lyrics workflows.

### Qobuz

- `Qobuz Credentials`:
  - `Qobuz App ID` can be changed when required.
  - `Qobuz user auth token` is required.
  - `Qobuz App Secret` is required.

### TIDAL

- `Tidal Credentials`:
  - `Client ID` is required.
  - `Client Secret` is required.
  - Existing access and refresh tokens can be supplied when available.
  - `User ID` is optional.
  - `Country Code` defaults to `US`.

### Amazon Music

- `Amazon Music Session`:
  - `Music host` defaults to `music.amazon.com`.
  - `Locale` defaults to `en_US`.
  - `Cookie` is optional and enables the authenticated Amazon Music session.
- Amazon Music downloads can also use an enabled `Public API Provider` without an authenticated Amazon Music session.

### SoundCloud

- Public tracks can be downloaded without a token.
- Open `Login → SoundCloud` to optionally connect your account:
  - Paste your SoundCloud OAuth token into `OAuth token`.
  - Click `Save token`.
- A saved token enables access to private tracks that your account can access.

### YouTube Music

- Open `Login → YouTube Music`.
- Enable the YouTube Data API for your Google Cloud project and configure an OAuth client with the redirect URI displayed on the login page.
- Enter your `OAuth client ID` and `OAuth client secret`.
- Click `Connect YouTube Music`, then complete Google's authorization flow to return to DeezSpoTag.

### Soulseek

- `Soulseek Connection`:
  - `slskd URL` is required.
  - `slskd API key` can be set if your slskd instance requires one.
- Soulseek support has been added, but is not yet fully reliable and remains a work in progress.

### Discogs

- `Token` is required.

### Last.fm

- `API Key` is required.
- `Username` is optional.

### BPM Supreme

- UI collects `Email`, `Password`, and `Library` (`Supreme` or `Latino`).

### Boomplay

- Open `Login → Boomplay`.
- Before logging in, drag `Boomplay Import` to your browser's bookmarks bar. The setup area is hidden after login.
- `Boomplay Session`:
  - Log in to your account at `boomplay.com` in your browser.
  - In Chrome, open `DevTools → Application → Cookies` and copy the `sessionID` cookie value.
  - Paste it into `Boomplay sessionID cookie` in DeezSpoTag, then click `Login`. Both the bare value and `sessionID=...` are accepted.
- To import a Boomplay playlist or album, open its page in your browser and click the saved `Boomplay Import` bookmarklet. It passes the item's numeric ID to DeezSpoTag.

### Plex

- `Server URL` and `Token` are required.

### Jellyfin

- `Server URL`, `API Key`, and `Username` are required.

### Navidrome

- `Navidrome Integration`:
  - `Server URL` is required.
  - `Username` is required.
  - `Password or token` is required.

### Beatport

- `Beatport Authentication`:
  - `Client ID` is required.
  - `Client Secret` can be saved when required by the Beatport API application.
  - `Redirect URI` must be DeezSpoTag's displayed Beatport callback URL and must also be registered with the Beatport API application.
  - `Scope` is optional.
- **Beatport has not been tested.**

Provider-specific features run only when that provider has valid credentials configured.

---

## Run With Docker Compose

Compose-only install is the primary deployment mode.

```bash
mkdir deezspotag && cd deezspotag
curl -L -o docker-compose.yml https://raw.githubusercontent.com/Lauqnan14/DeezSpoTag/main/src/docker-compose.yml
curl -L -o .env https://raw.githubusercontent.com/Lauqnan14/DeezSpoTag/main/src/.env.example
```

Create the host folders that will be mounted into the containers. These paths
match the compose defaults; use your own absolute paths on a NAS or server and
set the matching values in `.env`.

```bash
sudo mkdir -p \
  /path/to/deezspotag/data \
  /path/to/deezspotag/apple-wrapper/data \
  /path/to/deezspotag/apple-wrapper/session \
  /path/to/downloads \
  /path/to/review \
  /path/to/library

sudo chown -R <PUID>:<PGID> /path/to/deezspotag/data
sudo chown -R <PUID>:<PGID> /path/to/deezspotag/apple-wrapper
sudo chmod -R u+rwX,g+rwX /path/to/deezspotag
```

Then configure `.env` and start:

```bash
docker compose up -d
```

Open:

- `http://<your-server-ip>:8668`

Default initial login from the Docker Compose / `.env` template:

- Username: `DeezSpoTag`
- Password: `YourStrongPassword123!`

On first login, you will be forced to change the bootstrap username and password to your preferred credentials.

If your host uses Compose v1, replace `docker compose` with `docker-compose`.

---


### Common `.env` Values

- `DEEZSPOTAG_DATA_PATH` - app database, settings, logs, and persistent state
- `DEEZSPOTAG_DATA_PROTECTION_KEYS_DIR` (for multi-instance deployments, this must point to the same shared directory in every app instance)
- `APPLE_WRAPPER_DATA_PATH` - shared Apple wrapper control files
- `APPLE_WRAPPER_SESSION_PATH` - Apple wrapper login/session cache
- `DEEZSPOTAG_APPLE_WRAPPER_CONTROL_MODE` (`shared` recommended)
- `DOWNLOADS_PATH` - completed downloads
- `REVIEW_PATH` - review folder for files flagged by Shazam due to conflicting information.
- `LIBRARY_PATH` - existing media library root

For a more in-depth setup and usage guide, see the [DeezSpoTag Wiki](https://github.com/Lauqnan14/DeezSpoTag/wiki).

## Security Notes

- Host networking reduces network isolation between containers and the host.
- Keep the stack behind a reverse proxy and HTTPS when exposed externally.
- Restrict external access by network policy, IP rules, and/or upstream auth.
- Use strong credentials and rotate tokens regularly.

## Acknowledgements

DeezSpoTag was informed by ideas, architecture patterns, and implementation approaches from many open-source projects. Thanks to the creators and maintainers behind these projects:

- **deemix** (GPL-3.0) by Bambanah and contributors.
- **Lidarr** (GPL-3.0) by Team Lidarr.
- **MusicMover** (GPL) and contributors.
- **ShazamIO** (MIT) by dotX12.
- **SoulSync** (MIT-style license text) and contributors.
- **hifi-api** (MIT) by sachin senal.
- **Wolframe Spotify Canvas** (MIT) by the Wolframe Team.
- **boomplay-main** (MIT) by Okoya Usman.
- **idonthavespotify** (MIT) by Juan Rodriguez Donado.
- **apmyx** and contributors.
- **Kima Hub** (GPL-3.0) and contributors.
- **Mornye** and contributors.
- **lrclib** (MIT) by tranxuanthang and contributors.
- **OneTagger** (GPL-3.0) and contributors.
- **MusicBrainz Picard** (GPL-2.0-or-later) by the MetaBrainz community.
- **puddletag** (GPL) and contributors.
- **qobuz-artist-discography** (MIT/ISC components) by Paweł Januszek and contributors.
- **refreezer** (GPL-3.0) and contributors.
- **spotizerr-phoenix** (GPL-3.0) and contributors.
- **ATL.NET** (MIT) by Zeugma440.
- **Cinemagoria** by Iván Luna and contributors.
- **Meloday** and its maintainer community.
- **WhatsMyBitrate** by oren-cohen and contributors.
- **syrics-web** (MIT) by Akash R. Chandran.
- **wrapper** by WorldObservationLog.
- **Apple Music API / tooling references** including work by Myp3a and Sendy McSenderson.
- **amcore-hiro-go** (AGPL-3.0) by SyngUp and contributors — FairPlay device identity/GUID derivation and content-key handling ported to C# under `DeezSpoTag.Services/Download/Apple/FairPlay/`; see `LICENSE.amcore-hiro-go.txt` in that directory for the upstream license text.
- **Amazon Music API** (MIT) by NOT DELTA.
- **scdl** (MIT) by imthaghost and contributors.
- **SongMirror** (MIT) by Ahnaf An Nafee.
- **soundcli** (MIT) by bairon.
- **Crate** by TheOutdoorProgrammer and contributors.

If any project listed above needs correction or more specific attribution, open an issue and it will be updated.

---

## Disclaimer

DeezSpoTag is provided for educational, research, and private-use purposes only.
The author does not condone or encourage copyright infringement or unauthorized distribution of protected content.

DeezSpoTag is an independent third-party project and is not affiliated with, endorsed by, or sponsored by Deezer, Spotify, Apple Music, TIDAL, Qobuz, Amazon Music, or any other platform referenced by this software.

By using this project, you are solely responsible for:

- Ensuring your use complies with applicable local, national, and international laws.
- Reviewing and following the Terms of Service of all connected platforms.
- Obtaining any permissions or rights required for the content you access or process.
- Any legal or account-related consequences resulting from misuse.

This software is provided "as is", without warranties of any kind, express or implied.
The author assumes no liability for account bans, data loss, damages, or legal claims arising from use of this project.
