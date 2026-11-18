# Contributing

Use Windows x64 and .NET 10 SDK. See README for build/test commands. Start with the simulator;
automated tests must never modify host networking. Keep live integration tests in a disposable VM.
Add regression tests for enrollment, rollback, IPC authorization and dual-stack policy changes.
Do not weaken the explicit enrollment or live-mode gates to make testing easier.

Pull requests should describe behavior, validation performed and native/VM checks still needed.
Translations are JSON dictionaries: see [localization](docs/localization.md). Do not include real
adapter names, network addresses, credentials, monitoring history or personal diagnostic dumps.
By contributing you license your changes under the repository MIT license.

## Project layout

`Core` owns policy and transactions; `Networking` owns OS interaction; `Storage` owns SQLite;
`IPC` owns the transport and peer identity; `Service` owns authorization and serialization;
`App` owns presentation. A profile never grants permission to enroll an adapter.
