# Installed-service connection fix — 0.1.2

The user's installed service was confirmed Running/Automatic as LocalSystem, with
`NetSwitch.Control.v1` present. A read-only status probe using the real client reproduced
`UnauthorizedAccessException` at `NamedPipeClientStream.TryConnect`, before owner verification.

The shared client/server access mask lacked `PipeAccessRights.ReadAttributes`. Windows adds that
access requirement when opening the pipe. Existing same-user simulation tests granted FullControl
to the pipe owner, hiding the missing right in the production Authenticated Users grant.

A new regression creates a pipe with the production ACL shape: Network denied, SYSTEM FullControl,
Authenticated Users limited to ClientRights, and no current-user FullControl rule. The test failed
with the observed access-denied stack, then succeeded after adding only ReadAttributes. Existing
forged-owner rejection and no-CreateNewInstance checks still pass.

Graphify supplied the matching 0.1.1 source context at `c5f775e`; the changed pipe and test files were
then inspected directly. The fix does not change networking, profile data, enrollment/controller
rules, service startup mode or IPC commands. Replacing/restarting the installed service is left to
the user's normal 0.1.2 installer upgrade, since live-mode configuration was not changed or assumed.
