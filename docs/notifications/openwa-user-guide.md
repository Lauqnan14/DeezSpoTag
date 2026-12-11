# WhatsApp notifications with OpenWA

Use this guide to connect DeezSpoTag to your OpenWA session and set up its message
templates. All addresses, recipients and messages below are examples. Replace them
with your own settings; never publish your API key or personal connection details.

## What you need

- A working OpenWA instance with WhatsApp connected to a session.
- Its base URL, session ID, API key and the recipient's Chat ID.
- Network access from the DeezSpoTag container to OpenWA.
- The templates listed below, registered in that OpenWA session.

This guide describes the session-based OpenWA integration supported by DeezSpoTag.
Check that your OpenWA instance provides the template endpoints described in
[the registration guide](openwa-templates.txt). Other WhatsApp gateways may use a
different API.

## Connect DeezSpoTag

1. Open **Settings** and find the notification settings.
2. Select **OpenWA** as the outbound provider and enable outbound notifications.
3. Fill in the connection fields:

   | Field | What to enter |
   | --- | --- |
   | OpenWA base URL | The OpenWA server address, such as `http://openwa:2785`. Use an address reachable from the DeezSpoTag container. Do not append a session or message API path. |
   | Session ID | The ID of the connected WhatsApp session in OpenWA. |
   | Chat ID | The exact recipient or group ID supplied by OpenWA. |
   | API key | Your OpenWA API key. |

   No DeezSpoTag address is required. OpenWA only needs its own reachable base URL,
   session, recipient, API key and enabled notification channels. An existing internal
   connection is enough; DeezSpoTag does not send an application URL to WhatsApp.

4. Enable **Outbound** for each event you want on WhatsApp. **In-app** is a separate
   choice for the app's notification area.
5. Save the settings. When a key is saved, the **API key** field itself contains a
   constant mask and is read-only. Choose **Replace** to enter a new key, or **Cancel**
   to restore the saved-key mask without changing the stored credential. Saving
   without a replacement preserves the saved key. The real key is never sent to the
   browser, and the displayed mask is never submitted as a replacement. Missing or
   unreadable keys show an empty editable field with the corresponding prompt. A connection is only saved complete: the base URL, session
   ID, chat ID and a readable API key are all required, and an incomplete save is
   rejected with the missing part named instead of replacing your saved settings.
   Use **Disconnect OpenWA** to clear the saved base URL, session ID, chat ID and
   API key together and cancel outstanding deliveries for that connection; there is
   no separate key-removal action. The fields have separate jobs: the base URL locates
   the OpenWA server, the session ID selects the WhatsApp connection, the chat ID
   selects the recipient and the API key authenticates requests to OpenWA. A complete
   connection does not by itself prove a message was delivered; use **Test** and check
   the recipient separately. If a saved key cannot be read (for example after losing
   the deployment's Data Protection keys), enter a replacement key or disconnect.
6. After registering the templates, use **Test** and check the recipient's WhatsApp.
   This sends a real test message. A successful test checks the connection; also
   check a notification from the event you intend to use.

Inside Docker, `localhost` refers to that container. It usually does not refer to
your NAS, another container or your desktop.

The API key is encrypted at rest using ASP.NET Core Data Protection. Preserve the
deployment's persistent data and Data Protection keys when recreating or migrating
the container so saved secrets remain decryptable. Keep credentials out of template
bodies, screenshots, logs and published configuration examples.

## Copyable template definitions

Each record below defines one template. Register records **individually**; the array
is a reference collection, not a bulk-upload request. Keep each `name` and both
placeholders exactly as shown. DeezSpoTag fills in `{{title}}` and `{{body}}` when
sending; you do not create a separate template for each track, provider or batch.

```json
[
  {"name":"deezspotag_verification_required","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Verification required*","footer":null},
  {"name":"deezspotag_artist_new_release","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Artist release*","footer":null},
  {"name":"deezspotag_playlist_updated","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Watchlist update*","footer":null},
  {"name":"deezspotag_download_failed","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Download failed*","footer":null},
  {"name":"deezspotag_download_blocked","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Download needs attention*","footer":null},
  {"name":"deezspotag_provider_unhealthy","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Provider unavailable*","footer":null},
  {"name":"deezspotag_run_paused","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Run paused*","footer":null},
  {"name":"deezspotag_run_resumed","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Run resumed*","footer":null},
  {"name":"deezspotag_run_completed","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Run completed*","footer":null},
  {"name":"deezspotag_provider_recovered","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Provider recovered*","footer":null},
  {"name":"deezspotag_app_update_available","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Update available*","footer":null},
  {"name":"deezspotag_public_api_update_available","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Public API update*","footer":null},
  {"name":"deezspotag_genre_review_required","body":"*{{title}}*\n\n{{body}}","header":"*DeezSpoTag · Genre review required*","footer":null}
]
```

To register a record, use OpenWA's template management interface if available, or
follow the [GET, POST and PUT registration procedure](openwa-templates.txt#idempotent-registration-procedure).
Check for an existing name before creating a record. Update the existing record
when needed, and leave unrelated templates untouched. Saving the connection in
DeezSpoTag does not install these templates in OpenWA.

Headers describe the event; the body placeholders carry the changing content.
These definitions are reusable examples, not a claim that they are already
installed in your OpenWA instance.

## How grouped messages work

- **Public APIs:** related offline and verification warnings wait for a 60-second
  grouping window. Recoveries use a separate five-second window. Only the grouped
  messages go outbound; individual incidents remain in the app. Waiting groups
  survive app restarts. A recovery is sent at most once per resolved incident,
  only after its warning was accepted. Recoveries without a linked warning, or
  for a provider that has gone offline again, are omitted. Offline and recovery
  alerts are only sent while that provider's public download session is verified
  and the provider is enabled; verification-required notices still apply while a
  session is unverified. Brief outages are tolerated: an outage alert needs repeated
  failed checks spanning the outage grace (5 minutes by default), and a recovery is
  announced only after healthy checks stay stable for the recovery stability period
  (2 minutes by default). Both periods can be changed in the notification settings.
- **Downloads:** final failures are summarised after the whole download workload
  drains, including active processing and pending retries. Individual failure
  records can still appear in the app without producing individual outbound messages.
- **Watchlist:** the completed run supplies one summary covering its monitored
  playlists and artists, rather than an outbound message for every queued track.
- **Library-wide Enhancement:** pending genre/style findings are summarised after
  each completed coordinated batch. Repeated values appear once within that batch.
  Batches with no pending findings do not announce anything. There is no additional
  whole-run genre recap repeating those batch findings.
- **Other supported runs:** genre review recaps follow their completion behavior.

Very long summaries can arrive as numbered message parts. Those parts belong to
one summary, rather than separate per-file incidents.

## Example messages

These illustrate what a recipient can read. Exact wording and counts depend on the
event; the examples are not additional templates or promises of a particular result.

### Genre/style findings after an Enhancement batch

```text
DeezSpoTag · Genre review required

DeezSpoTag — Enhancement batch 2 of 6: 2 genre/style values need review

• Kenyan Urban Mix — unrecognised value awaiting classification (Genre)
• Afro Soul / R&B — combined value awaiting review (Style)

Review these values in DeezSpoTag → Genre Intelligence.
```

This counts distinct flagged values, not the number of files. A value can be
encountered in several files. The message asks for review; it does not approve a
classification or change tags on your behalf. Findings reviewed before delayed
delivery are rechecked so resolved findings are not sent as outstanding work.

Genre/style WhatsApp messages carry the findings themselves and the plain review
instruction above. No application URL is needed to send them; the in-app notification
keeps its relative link to Genre Intelligence for review inside DeezSpoTag.

### Download failures after the workload finishes

```text
DeezSpoTag · Download failed

2 downloads could not be completed

• Drake — One Dance
• Drake — Passionfruit

Open DeezSpoTag to review the final failures.
```

### Watchlist run summary

```text
DeezSpoTag · Watchlist update

Watchlist run completed

Playlists checked: 3
Monitored artists checked: 5
Tracks queued: 12

Playlist: Weekend favourites — 8 tracks queued
Artist: Example Artist — 4 tracks queued
```

Queued tracks have been added to the download workflow; this does not mean their
downloads have already succeeded.

### Public provider recovery

```text
DeezSpoTag · Provider recovered

2 public API providers recovered

• Provider A
• Provider B
```

## Quiet hours

Enable quiet hours if you want outbound messages held overnight. The initial time
range is **21:00–08:00**; quiet hours are not enabled merely by having those defaults.
The schedule uses the application's/container's configured local timezone. Configure
that timezone in your Docker deployment; there is no separate timezone input here.

In-app alerts remain active. Outbound messages wait until quiet hours end and are
reconciled before delivery. Successfully verified session warnings clear instead
of sending an obsolete warning later. Quiet hours do not require another OpenWA
template.

## If a message does not arrive

1. Confirm OpenWA's WhatsApp session is connected and the Chat ID is correct.
2. Confirm DeezSpoTag can reach the configured OpenWA base URL from its container.
3. Check the global outbound setting and the event's **Outbound** switch.
4. Check quiet hours and the delivery state in the app's notification area.
5. Confirm the exact template name exists in the configured OpenWA session with
   `{{title}}` and `{{body}}` intact.
6. For genre/style messages, check whether the findings are still pending review.

Provider acceptance does not prove that WhatsApp delivered a message to the
recipient. Check the recipient device before treating an end-to-end test as complete.
