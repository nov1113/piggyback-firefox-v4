# Piggyback for Firefox (version 0.1)

The proxy is NOT needed for this. Remove the manual proxy setting in Firefox first.

## Build (first time needs internet to download packages)
    cd Piggyback.Extension
    dotnet publish -c Release
Later offline builds: `dotnet publish -c Release --no-restore`

## Load
1. Open about:debugging#/runtime/this-firefox
2. "Load Temporary Add-on..." and choose
   Piggyback.Extension\bin\Release\net10.0\publish\wwwroot\manifest.json
3. Click the Piggyback toolbar button (it may be under the puzzle-piece icon).

After code changes: publish again, then click "Reload" in about:debugging.
Firefox removes temporary add-ons when it closes.

## Test
1. Start the proxy project (`dotnet run`) only to serve the test page.
2. Open http://127.0.0.1:8878/test/page in a new tab.
3. In Piggyback, tick that tab. Capture starts from the next request, so reload the tab.
4. Press Send on the test page.
Expect: a main_frame GET and a main_frame POST, with the request and response bodies.
5. Export JSON. Tick "Mask secrets" and the password shows as ***.
6. Fetch/XHR: tick a tab of your own app that calls an API; rows show type xmlhttprequest.

## Check another user id
1. Tick the tab, reload, and open the call that returns the data (often the xmlhttprequest after the page load).
2. In "Check another user id", make sure {id} sits where the user id is, in the URL or the body.
   For non-GET requests tick the confirmation box; re-sending may change data.
3. Enter the id, keep or change the field name ("remark"), and press Send request.

It re-sends with that entry's headers and your current cookies. For each role, record the
status and compare with what that role should see. Seeing another user's remark without
permission is an access-control bug. If your own profile request fails too, the replay
differs from the page's request (for example the server checks Origin).
Not supported: file uploads and binary bodies. Replayed requests are not logged.
The re-send comes from the extension, so a server that checks Origin may reject it.

Formatted JSON (screen and export) also opens JSON stored inside string values, so a
field that was text on the wire can appear as an object. HTML is not reformatted.

## DNS cases
Open an entry to see "Network and DNS". Reload the tab for each case.

| WARP | Firefox DNS over HTTPS | Record |
|---|---|---|
| On | Off | server IP, secure DNS flag, any error |
| On | Increased or Max | same |
| Off | Off | same |
| Off | Increased or Max | same |

Also try a name that does not exist (for example https://no-such-host.invalid/):
expect an entry with an error and a lookup error.

The extension cannot see DNS packets, WARP's internals or which VPN is active, so
note the WARP state yourself. The lookup is an extra query made by the extension.

## Limits
- Not captured: service worker requests, WebSockets, private windows, images, scripts, CSS.
- Uploaded file contents may be missing. Bodies are cut at 5 MB.
- Rows highlighted yellow are incomplete.
- Tab selection resets when the add-on or Firefox restarts. Logs stay in IndexedDB
  until you press Clear or the add-on is removed.
- Secrets (cookies, tokens, passwords) are NOT masked unless you tick the box. Masking
  applies to exports only and is name-based: check files before sharing them.
- Only test systems you own or are authorized to test.
