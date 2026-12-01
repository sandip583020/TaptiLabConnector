# Tapti Lab Connector

A small Windows service that runs on a PC in the laboratory. It receives results from analyzers
(Sysmex XN-L and other ASTM E1381/E1394 analyzers, over the lab network or a serial cable),
stores each message safely on the PC **before** acknowledging it to the analyzer, and sends it to
HMS over an outbound HTTPS connection. HMS matches the result to the patient's bill and shows it
on the Lab Report Dashboard for the pathologist to verify.

The connector never interprets results: it forwards the analyzer's message exactly as received.
Nothing needs to be opened on the hospital's internet firewall.

## Requirements

- **Windows 10 or Windows 11, 64-bit only.** The PC should stay on while the analyzers run.
- **Outbound HTTPS (port 443)** from this PC to the HMS server address.
- For a LAN analyzer: a **free TCP port** on this PC (5000 by default) and a fixed IP address for
  the analyzer (or its IPU PC).
- For a serial analyzer: a COM port (built-in or a USB-to-serial adapter).
- Administrator rights to install and to open the Settings app.

## Install

1. Run `TaptiLabConnector-Setup-<version>.msi` (HMS → Lab Machine Integration → **Download
   connector**). Windows asks for administrator approval.
2. The installer adds:
   - the **Tapti Lab Connector** Windows service (starts automatically, runs as the restricted
     account `NT SERVICE\TaptiLabConnector`, restarts itself after a failure: 1 min, 1 min, 5 min);
   - a Windows Firewall rule that lets only this service accept connections, and only from the
     local subnet;
   - **Tapti Lab Connector Settings** in the Start menu;
   - the data folder `C:\ProgramData\Tapti\LabConnector`, readable only by the service, SYSTEM and
     Administrators.

## Pair with HMS

1. In HMS open **Lab Machine Integration** and click **Add connector**. HMS shows three values:
   **Server address**, **Hospital code** and **Pairing code** (valid for 15 minutes).
2. On the lab PC open **Tapti Lab Connector Settings** → **Connection**, enter the three values and
   click **Pair**. The connector shows "Paired as … Ask the HMS admin to approve this connector."
3. In HMS, an administrator clicks **Approve** on the new connector. Until then the connector keeps
   every result on this PC and sends it after approval.
4. In HMS open **Lab Report Machine**, mark the analyzer as interfaced, choose this connector, the
   connection (LAN port or COM port settings) and **the analyzer's IP address**. The connector
   refuses a LAN analyzer without an IP address — otherwise any computer on the network could send
   results. Then map the analyzer's test codes to HMS parameters.

The connector picks up the machine settings from HMS within a minute; the **Status** tab shows each
machine and whether the analyzer is connected.

## Sysmex XN-L (XN-330/350/450/550) host settings

Set these on the analyzer's IPU (Settings → Host communication). Confirm the exact menu with the
Sysmex engineer:

| Setting | Value |
|---|---|
| Protocol | ASTM 1381-02 (low level) / ASTM 1394-97 (records) |
| Host IP address | the IP address of **this PC** |
| Host port | 5000 (the LAN port entered in HMS) |
| Serial (if used instead of LAN) | 9600 baud, 8 data bits, no parity, 1 stop bit (8N1) — confirm on the IPU |
| Send | automatically after each measurement |

## Host query (analyzer asks which tests to run)

With host query the analyzer reads the tube barcode, asks the connector which tests the bill
ordered, and runs only those. Optional — without it the analyzer runs its default tests and HMS
matches the results to the bill as before.

1. **HMS**: open **Lab Report Machine**, edit the analyzer, tick **Analyzer asks for orders** and
   choose **When no order is found**: *Run default tests* (Sysmex `Y`, the default) or *Do not run*
   (Sysmex `X`, the tube is not aspirated). A tube is ordered only when at least one of its
   tests' parameters is mapped on the machine's **Parameter mapping**. Analyzers run whole
   panels, so if any code of a panel (for example CBC) is mapped, every orderable code of that
   panel is ordered, even the codes that are not mapped.
2. **Analyzer**: on the Sysmex IPU enable **host query** (ask the host for orders) — the Sysmex
   engineer sets this in the host communication settings.
3. The connector downloads the order list from HMS every minute (sample number and test codes
   only — no patient names, kept in `C:\ProgramData\Tapti\LabConnector\orders.db` for 48 hours).
   A tube not in the list yet is looked up in HMS once (5-second limit); if HMS cannot be reached,
   or the bill has no tests for this machine, or the barcode could not be read (`ERR…`), the
   analyzer gets the **When no order is found** answer.

Each query writes one line to the connector log, for example
`Order query from XN-550 for sample 2611300042: 3 tests sent (from the local order list)`.
Check the path without an analyzer with the simulator:
`dotnet run --project src\Tapti.LabConnector.Simulator -- --port 5000 --query 2611300042`
(prints the report type Q / Y / X and the test codes).

| Symptom | What to do |
|---|---|
| Log says "\"Analyzer asks for orders\" is off for this machine in HMS" | The analyzer is set to ask but HMS is not: tick **Analyzer asks for orders** in HMS, or turn host query off on the IPU. |
| Every tube runs the default tests | Check the bill has tests in this machine's report group with mapped codes, and that the connector status shows HMS reachable. |
| "The barcode could not be read" | Re-label or re-seat the tube; the analyzer reported a barcode read error. |

## Capture-only mode (before go-live)

To collect real messages from an analyzer before HMS is set up (Phase 0), open Settings →
**Connection**, tick **Capture-only**, add the machine (name, LAN port and the analyzer's IP
address, or COM port settings) and click **Save capture settings**. Each received message is saved
to `C:\ProgramData\Tapti\LabConnector\capture\<date>\` and nothing is sent to HMS. Patient name,
ID and date of birth are masked in these files. Untick the box to return to normal operation.

## Logs and status

| What | Where |
|---|---|
| Service log (connections, uploads, problems) | `C:\ProgramData\Tapti\LabConnector\logs\connector-<date>.log` (14 days) |
| Received messages, patient identity masked | `C:\ProgramData\Tapti\LabConnector\trace\trace-<date>.log` (14 days) |
| Current status | Settings → **Status** (from `status.json`, updated every 10 s) |
| Results waiting to be sent | Settings → Status → Queue (kept in `outbox.db`, encrypted) |

Settings → **Live log** follows both logs; **Test message** sends a sample analyzer message to a
machine on this PC to check the whole path.

## Troubleshooting

| Symptom | What to do |
|---|---|
| Status says "Service is not running" | Click **Start service** on the Status tab. If it stops again, read the Connector log on the Live log tab. |
| "Cannot reach …" | Check the internet connection and that `https://<server address>` opens in a browser on this PC. Results are kept and sent later. |
| "Waiting for approval in HMS" | Ask the HMS administrator to approve the connector in Lab Machine Integration. |
| "Revoked in HMS — pair again" | The connector was revoked in HMS. Create a new pairing code in HMS and use **Re-pair**. Queued results stay on this PC. |
| Machine shows "Not connected" | Check the analyzer's host IP and port, that both are on the same network, and that the analyzer's IP in HMS matches the analyzer. The log shows "Refused connection from …" when another IP tries to connect. |
| Serial machine shows "Port open, waiting for analyzer" | The COM port works but the analyzer has sent nothing yet: check the cable and the baud rate / parity on both sides. |
| "Cannot listen on port 5000" | Another program uses the port. Choose another port in HMS and on the analyzer. |
| Some stored results could not be read | The PC's protection keys changed (e.g. the data folder was copied from another PC). Contact Tapti support; resend those results from the analyzer. |

## Uninstall

Windows Settings → Apps → **Tapti Lab Connector** → Uninstall. The service, program files, firewall
rule and Start-menu entry are removed. The data folder `C:\ProgramData\Tapti\LabConnector`
(pairing key, queued results, logs) is kept so a reinstall continues where it stopped; delete it by
hand to remove everything, and revoke the connector in HMS.

## For developers

```powershell
dotnet build TaptiLabConnector.sln -c Release
dotnet test tests\Tapti.LabConnector.Tests -c Release
.\build.ps1                         # tests, publishes, builds artifacts\TaptiLabConnector-Setup-<version>.msi
.\build.ps1 -SignCert path\to\codesign.pfx -SignPassword (Read-Host -AsSecureString)
dotnet run --project src\Tapti.LabConnector.Service -- --console   # run the service in a console
dotnet run --project src\Tapti.LabConnector.Simulator -- --port 5000 --file samples\xn550-cbc.astm
dotnet run --project src\Tapti.LabConnector.Simulator -- --port 5000 --query 2611300042   # host query
```

- Requires the .NET 9 SDK. The installer uses the WiX Toolset v5 SDK (restored from NuGet).
- **Code signing:** the code-signing certificate is a purchase by the owner (Tapti Technology).
  Without `-SignCert` the programs and the MSI are unsigned and Windows SmartScreen warns when the
  MSI is opened. `signtool.exe` comes with the Windows SDK.
- Projects: `Core` (ASTM framing, storage, HMS client), `Service` (Windows service), `Settings`
  (WinForms app), `Simulator` (analyzer simulator), `Tests`, `installer` (WiX MSI).
- Design: `HospitalManagementFront\docs\superpowers\specs\2026-11-30-lab-machine-integration-design.md`.
