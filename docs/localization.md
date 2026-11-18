# Translations

The dashboard follows the Windows display language by default. Settings → Language can override
it. The choice is saved per user in `%LocalAppData%\NetSwitch\settings.json`. English is the
fallback for every missing key. Polish is included and can be selected without restarting.

To add a community language, copy `src/NetSwitch.App/Translations/en.json` to a standard
Windows/.NET culture filename such as `de.json`, `pt-BR.json` or `uk.json`. Translate the values,
preserve the keys, and change `_name` to the language's own name. UTF-8 JSON is required. Place
the file alongside the application in `Translations`, or per user in
`%LocalAppData%\NetSwitch\Translations`, then restart. Per-user catalogs override packaged
catalogs for that culture. Invalid files and files above 256 KiB are ignored. A regional culture
falls back to its parent language, then English. No source-code changes are needed.

Use short action labels where possible; verify long translations at the minimum window size.
Never translate profile JSON property names or enum values: these are a shared data format,
not user interface strings. Adapter names, user profile names, service diagnostics and Windows
exception details come from external sources and may remain in the source language. Known
service error codes have localized messages. Submit additional codes with translations in both
packaged catalogs. The monitor displays IPv4 and IPv6 independently.

The Traffic tab calculates receive/send rates from successive cumulative adapter counters and
monotonic elapsed time. It retains up to 120 graph points while the dashboard runs. Counter
resets, missing adapters and gaps over 60 seconds establish a new baseline. Usage totals are
Windows adapter counters, not monthly billing totals. Uptime is explicitly the percentage of
healthy retained historical samples per address family; it does not imply continuous coverage.
Profile name, favorite and preferred-adapter fields synchronize with the JSON editor; Update JSON
applies the fields explicitly, and Save also applies changed fields.

The tray's left-click action cycles favorites. The context menu lists every profile and provides
Open and Quit. Closing the window hides it; Quit stops the dashboard only. The service runs
independently. Simulation uses a separate pipe owned by the current user and synthetic
administrative permissions only within the isolated simulator. The live dashboard normally runs
without elevation; explicitly run it as administrator to enroll adapters or authorize controllers.

## IPC security

Live pipes are owned by LocalSystem. The dashboard checks the Windows-reported pipe owner
before sending a request, rejecting a pipe impersonating the installed service. The server
protects its ACL, denies the Network SID and grants local authenticated users only data transfer,
read-permissions and synchronization rights; it does not grant CreateNewInstance. Inspection is
available to those users, while mutations require a controller or elevated administrator token.
Enrollment and controller changes require an elevated administrator. The service also checks
authorization at dispatch. Windows token identity is obtained under pipe impersonation, never
from JSON. Each connection permits one frame with a 1 MiB limit and a 15-second deadline.

Simulation uses a separate name, current-user-only ACL, current-user owner validation, and the
same bounded protocol. Pipe names cannot contain remote paths. No IPC test mutates a host
network configuration.

References: [Windows named-pipe security](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipe-security-and-access-rights),
[Pipe ACL creation](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.namedpipeserverstreamacl.create),
[Client access rights](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.namedpipeclientstream.-ctor).
