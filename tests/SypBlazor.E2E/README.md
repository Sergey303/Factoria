# SypBlazor browser E2E

This suite launches the real Blazor Server application and drives Chromium
through Playwright/CDP. The test never opens or edits a production cassette.

## Run on rdc-project

Prerequisites: .NET 10 SDK, Python 3, Node.js, `curl`, global Node package
`playwright`, and a running Chromium CDP server on `127.0.0.1:9222`.

```sh
bash tests/SypBlazor.E2E/run.sh
```

Set `CDP_URL=http://host:port` to connect to another approved browser, and
`E2E_PORT=18839` to choose a fixed application port if needed. Each run
publishes SypBlazor into a new temporary directory, creates an isolated
`source.fog`, RRAdapter database, configuration and synthetic test user,
then launches the app on loopback. The browser context is isolated from the
existing Chromium tabs. The runner stops only its own app process.

## Covered (9 assertions)

- Anonymous page opens, without editing controls
- User can sign in and see editing controls
- Editing name and description persists in Fog; existing RDF link survives
- Browser reload shows saved content
- Name search returns a clickable result
- Cancel discards unsaved edits
- New person creation saves and navigates to the new record
- A stale generation rejects a write and shows a warning without killing Blazor
- No unhandled browser-side page errors

The output directory (printed after the run) retains `results.json`,
`server.log`, `publish.log`, the isolated Fog and screenshots
(`anonymous.png`, `saved.png`, `conflict.png`). Remove these only when no longer
needed for diagnosing the test run.

## Deliberately not covered

Real Windows cassette trees such as `D:\projects\iis\cassettes`, media-file
routes, PDF/video/audio previews, physical power failure, and multi-user
browser sessions. Delete-by-click was not verified in this run. Running
this suite proves the supported synthetic browser workflows only, not the
correctness of a production archive deployment.
