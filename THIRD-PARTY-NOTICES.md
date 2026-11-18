# Third-party notices

NetSwitch source is MIT licensed. Self-contained installers also contain separately licensed components:

- .NET runtime, Windows Desktop runtime (WPF/Windows Forms), Microsoft.Data.Sqlite and Microsoft.Extensions:
  Copyright .NET Foundation and Contributors / Microsoft Corporation. MIT license. Runtime license
  and upstream third-party notices are included in `licenses/dotnet` and `licenses/windowsdesktop`.
- SQLitePCLRaw (core, provider, bundle and native packaging) 2.1.13:
  Copyright 2014–2024 SourceGear, LLC. Apache License 2.0; see `licenses/sqlitepclraw`.
  Upstream: https://github.com/ericsink/SQLitePCL.raw. SQLite itself is public domain:
  https://sqlite.org/copyright.html. These upstream files were not modified.

NuGet package metadata records exact dependency versions and license expressions. WiX is a build
dependency, not part of the installed application runtime; its notices/terms remain in its NuGet package.
Test tools (xUnit and Microsoft.NET.Test.Sdk) are development dependencies and are not shipped in the MSI.
Review and refresh these notices when upgrading dependencies or redistributing a changed build.
