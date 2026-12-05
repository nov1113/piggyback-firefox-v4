# Piggyback - step 1a: HTTP capture proxy and page fetch

## 1. Common Issue: Windows says "An Application Control policy has blocked this file"
The build ran, but Windows would not start the new unsigned program.
Find the blocking policy in Event Viewer:
Applications and Services Logs > Microsoft > Windows > CodeIntegrity > Operational.

- Work or school PC: ask IT for an approved development setup or exception.
- Your own PC: check Windows Security > App & browser control > Smart App Control.
  Turning it off lowers protection for the whole PC and, depending on the Windows
  version, may not be reversible without a reset. A development VM avoids that.

## 2. Run
    cd Piggyback.Proxy
    dotnet run
Copy the "API token" line.

## 3. Test in PowerShell (second terminal)
Capture through the proxy:

    curl.exe -x http://127.0.0.1:8899 -H "X-Piggyback-Tab: 7" -d "user=alice&note=test" "http://127.0.0.1:8878/test/echo?a=1"

Read records as formatted JSON:

    curl.exe -H "X-Piggyback-Token: PASTE_TOKEN" "http://127.0.0.1:8877/api/records"

Fetch a public page with no login (HTTPS works; needs internet for internet sites):

    $headers = @{ "X-Piggyback-Token" = "PASTE_TOKEN" }
    (Invoke-WebRequest -UseBasicParsing -Method Post -Uri "http://127.0.0.1:8877/api/fetch" -Headers $headers -ContentType "application/json" -Body '{"url":"https://example.com/"}').Content

For an offline check, use "http://127.0.0.1:8878/test/echo" as the url.

`responseBody.content` is the raw body. `responseBody.parsed` holds JSON as an
object, or for HTML: title, meta, links, scripts, forms and text.
Fetch does not run page JavaScript, so script-rendered content is not included.

## 4. Firefox, today (no extension yet)
1. Settings > General > Network Settings > Settings.
2. Manual proxy configuration: HTTP Proxy 127.0.0.1, port 8899. Tick
   "Also use this proxy for HTTPS".
3. For localhost sites: in about:config set
   network.proxy.allow_hijacking_localhost to true.
4. Browse an http:// page, then read the records. HTTPS pages load but are not recorded.
5. Afterwards, undo both settings.

## 5. Firefox, loading the extension (once it is built, step 3)
1. Open about:debugging#/runtime/this-firefox
2. Click "Load Temporary Add-on..." and pick the extension's manifest.json.
3. Allow site access if asked: about:addons > the extension > Permissions.
4. After code changes click "Reload". It is removed when Firefox closes.

## Ports and limits
8899 proxy, 8877 API, 8878 test target, all loopback only.
Records are in memory only. Bodies are captured up to 5 MB.
Only test systems you own or are authorized to test.
