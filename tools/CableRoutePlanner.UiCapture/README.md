# UI capture

Exports the client area of native Avalonia windows with the real bundled Minsk
data. Uses isolated application settings under the output directory and creates
one sample saved route there. Choose a fresh output directory for each run.

```sh
dotnet run --project tools/CableRoutePlanner.UiCapture -c Release -- samples/real-geodata-fixtures/minsk artifacts/ui-capture/local
```

Requires a graphical desktop (Windows or Linux X11/Wayland). `environment.json`
records the actual OS and runtime. Captures map overview/rotation, search, manual
coordinates, points, calculated route, saving/renaming, saved routes, settings
top/bottom, narrow widths 320/360/393/420 and landscape 800×420.

Narrow windows are layout previews, not Android device evidence. Alternative
button labels are temporary changes to the capture window, not app preferences.
GPS is unsupported in the desktop composition root, so its button must be absent
in both desktop versions. Android GPS state transitions are covered by
`LocationUiTests`.

On pull requests, the existing Windows CI job captures both the PR code and its
base revision using the same driver. Images and OS metadata are included in the
`desktop-Windows` artifact under `ui-capture/before` and `ui-capture/after`.
Windows Server 2022 captures do not certify Windows 7 or Windows 10.
