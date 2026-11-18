# Optional update notifications

Settings → App updates shows the version from the dashboard assembly's informational-version
metadata. Automatic checks are enabled by default and can be turned off per Windows user.
The dashboard checks after its first view is ready and every 24 hours while it remains open.
The last attempt is persisted, so restarting cannot trigger another automatic request within
24 hours. Failed attempts are throttled too. **Check now** bypasses both the automatic toggle
and the daily throttle. Turning automatic checks off cancels an automatic request already in
progress; manual checks remain available.

A newer stable version produces one prompt per version. The prompt decision is persisted;
restarting does not repeat it. Manual checks still show the available version and a
**Download update…** button after that prompt has been dismissed. This button only opens the
verified GitHub release web page in the default browser. **Open GitHub releases** always opens
the repository's `releases/latest` page, even if the API check fails. The dashboard does not
download an MSI, launch an installer, request elevation, stop the service or change network
configuration. Users review release notes, download and install updates themselves.

## Private repository limitation

`chillyfrog123/NetSwitch` currently remains **private**. No credentials or personal GitHub tokens
are embedded, requested, read from the GitHub CLI, or sent by the dashboard. Anonymous API
checks cannot inspect a private repository and usually receive HTTP 404. A manual check
explains that updates are private or unavailable. Automatic failures stay quiet. The browser
release-page button allows users to authenticate directly with GitHub using an authorized
account. This implementation will not reliably announce private releases until a separate,
explicitly designed authentication or public update-metadata channel exists.

## Request and URL boundaries

Only the fixed HTTPS GitHub endpoint
`https://api.github.com/repos/chillyfrog123/NetSwitch/releases/latest` is queried. The request
has an application User-Agent, GitHub JSON Accept header and API-version header. There is no
Authorization header or cookie jar. Redirects are disabled. Requests and response reads share
a 10-second deadline. The decompressed JSON body is limited to 64 KiB, including streaming
responses without Content-Length. No release notes, asset URLs or executable content are run.

The response must describe a published, non-prerelease release with a strict stable semantic
version tag (`v0.1.1` or `0.1.1`; build metadata is allowed). Numeric major/minor/patch determine
whether it is newer; drafts, prereleases, malformed versions and untrusted page URLs are
rejected. The release URL is constructed locally and verified to be HTTPS on `github.com`,
under the exact `chillyfrog123/NetSwitch/releases/tag/` path, with no credentials, custom port,
query or fragment. API-provided download URLs are never used. ETag caching is intentionally
not used; the daily attempt throttle limits requests without retaining unverified release data.

Language and update preferences share `%LocalAppData%\NetSwitch\settings.json`. Older
language-only settings migrate with automatic checks enabled. Saving language preserves the
update toggle, last-check time and last-prompted version. Settings are replaced atomically.

## Verification

Updater tests use an injected fake HTTP handler; no external requests or installer execution
are needed. Cases cover newer/equal/older stable versions, prerelease/draft rejection,
malformed data/tags and unsafe URLs, private/not-found responses, limits and network errors,
body limits, cancellation, off/throttle/manual behavior, prompt deduplication across restart,
and migration/persistence alongside language. A normal dashboard launch against a private
repository can only verify the unavailable state; a real available-update prompt requires
publicly readable metadata or an injected test source.

Reference: [GitHub's latest-release API](https://docs.github.com/en/rest/releases/releases#get-the-latest-release)
allows anonymous access only for public resources and describes stable, non-draft releases.
