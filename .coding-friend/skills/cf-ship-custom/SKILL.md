## Before

This is a **version bump + changelog + ship** workflow for PopGuy. macOS, Windows and Linux share
**one version and one GitHub release**: tag `vX.Y.Z`, marked *Latest*, holding the macOS zip +
DMG, the Windows packages (Setup.exe, Portable.zip, full nupkg and Velopack feed, for **x64
and ARM64**) and the Linux packages (`PopGuy-linux-{x86_64,aarch64}.AppImage`,
`PopGuy-linux-{amd64,arm64}.deb`, `SHA256SUMS-linux.txt`). The release is driven **from this machine** by `scripts/ship.sh`: the macOS app is built, signed and notarized here (the local archive uses
a warm SPM/Metal cache, far faster than an always-clean CI runner), the Windows app is
built by GitHub Actions (`windows-release.yml`, started by the tag push), never on this Mac, and
the Linux app is built by `ship.sh`'s Linux leg (`scripts/linux-leg.sh`) in the Linux build VMs
(arm64 and amd64), then published to the release, the apt repository
(https://apt.coprimal.dev/popguy/) and the signed AppImage update feed (`linux/update-feed.json`).
`deploy-pages.yml` then publishes the website, `appcast.xml` and the Linux feed to Pages.

This **Before** section handles prep (commits → version → changelogs → file updates). The
**After** section runs the release.

**Fully autonomous — never ask the user anything.** Running `/cf-ship` is the approval for
the whole flow: version bump, the three changelogs, commit, push to `main`, and `scripts/ship.sh`
(public GitHub Release + appcast + apt + Linux feed). Do not ask to confirm the version, do not ask to review
the changelogs, do not ask before pushing or before `ship.sh`. Decide with the rules below and
keep going. These overrides beat the generic cf-ship rules:

- Releases run from `main` only. On any other branch, stop with
  `"Releases ship from main only (current branch: <branch>)."`; merging is the user's call.
- Pushing the `release: vX.Y.Z` commit straight to `main` is expected (this repo releases
  from `main`); skip cf-ship's "never push to main" warning.
- **Never create a PR** — skip cf-ship's PR step.
- A version in the hint (e.g. `/cf-ship 1.5.0`) is used as-is, skipping Step B2's classification.
- The only stops are hard failures you cannot fix: a test that still fails after one re-run,
  a build/notarize/publish script exiting non-zero, a failed Windows CI run, a failed Linux leg,
  the branch is not `main`, no user-facing commits on any platform (Step B1), or a feature/fix
  that is missing on a platform (the parity gate in Step B1).
- **Waiting is not a stop.** `ship.sh` stopping before the tag with "wait and re-run, or pass
  --no-linux" (`linux-leg.sh` exited 75: the Linux lock is held, or another project's Linux VM
  runs) means wait about 20 minutes (ScheduleWakeup) and re-run `scripts/ship.sh`; nothing was
  tagged or published. Use `scripts/ship.sh --no-linux` only when
  the user asked for a release without Linux.
  A test that fails once and passes on re-run is flaky: record it with `capture-later.sh`
  and continue.

**One-time transition (the first shared release, 1.4.0).** This paragraph applies **only while
`git tag -l v1.4.0` and `git ls-remote --tags origin v1.4.0` both print nothing**. Once
`v1.4.0` exists (here or on origin), ignore it entirely and use Steps B1 and B2 as written; the
user may delete it from this guide in a separate docs commit. Until then macOS shipped
`vX.Y.Z` releases (last `v1.3.2`) and Windows its own `windows-vX.Y.Z` releases (only
`windows-v0.1.0`, not *Latest*). For this one release:

- The version is **1.4.0** for both apps (`bump-version.sh 1.4.0` moves the csproj from 0.1.0),
  whatever Step B2's classification says.
- The Windows commits of Step B1 start at `windows-v0.1.0`, not at `v1.3.2` (that range holds
  the whole port): `git log windows-v0.1.0..HEAD --oneline --no-merges -- windows/ .github/workflows/windows*.yml`.
- Installs of `windows-v0.1.0` do not auto-update to it (their updater reads only `windows-v`
  releases): say in the summary that 0.1.0 users reinstall once from the Latest release.
- The website's Windows buttons point at `/releases/latest/download/…` and 404 until this
  release is published (Latest is `v1.3.2`, without Windows assets), so ship it right away.

Drop this paragraph once 1.4.0 is published (the user does it; the tag check above already
turns it off).

### Step B0.9: Refresh "More apps from Coprimal"

Keeps the README line and the landing page section in step with the list of Coprimal apps, so a new app shows up here on the next ship. Run it on every ship, before anything else is committed. With `--dry-run`, only say what would change.

1. Read the list (the single source, kept in the coprimal.dev repo; each app has `id`, `name`, `repo`, `url`, `description`, `icon`). If it cannot be read, warn and go on: this step never blocks a release.

   ```bash
   apps=$(mktemp); gh api repos/Coprimal/coprimal.dev/contents/apps.json -H 'Accept: application/vnd.github.raw' > "$apps"
   ```

2. `README.md`: the last section, whose heading ends with `More apps from Coprimal`, holds one line. Make it equal to the output of this command (this app, `Coprimal/PopGuy`, is left out):

   ```bash
   jq -r --arg self "Coprimal/PopGuy" '[.apps[]|select(.repo!=$self)|"[\(.name)](\(.url))"]|join(" · ")' "$apps"
   ```

3. Landing page `website/src/pages/HomePage.jsx`: replace everything between the JSX markers `{/* more-apps:start */}` and `{/* more-apps:end */}` with the items below (same markup the page already has, one `<li>` per app). The page is JSX, so convert the output: `class=` to `className=` and a self-closed `<img ... />`, e.g. pipe it through `sed -e 's/class=/className=/g' -e 's/loading="lazy">/loading="lazy" \/>/'`. Never touch the section's heading, its CSS or anything outside the markers. If the markers are missing, stop and tell the user.

   ```bash
   jq -r --arg self "Coprimal/PopGuy" '
     def esc: gsub("&";"&amp;")|gsub("<";"&lt;")|gsub(">";"&gt;")|gsub("\"";"&quot;");
     .apps[]|select(.repo!=$self)|
     "<li><a class=\"more-apps__item\" href=\"\(.url)\" target=\"_blank\" rel=\"noopener\"><img src=\"\(.icon)\" width=\"40\" height=\"40\" alt=\"\" loading=\"lazy\"><span class=\"more-apps__tip\" role=\"tooltip\"><strong>\(.name|esc)</strong>\(.description|esc)</span></a></li>"' "$apps"
   ```
4. If `git diff -- README.md website/src/pages/HomePage.jsx` shows a change, on `main` commit only those paths with the message `docs: refresh More apps from Coprimal` and push. Do it before the release steps, so the tree is clean again. Off `main`, leave the change uncommitted and say so in the summary. No change means nothing to say.

### Step B1: Collect unreleased commits

```bash
git rev-parse --abbrev-ref HEAD   # must be main (see above)

# Last product release (vX.Y.Z only; plain `git describe` can return another tag shape)
LAST_TAG=$(git describe --tags --abbrev=0 --match 'v[0-9]*' 2>/dev/null || echo "")
echo "Last tag: $LAST_TAG"

# macOS commits — exclude website/, appcast, the Windows and Linux apps, and meta commits
git log ${LAST_TAG:+"$LAST_TAG..HEAD"} --oneline --no-merges \
  -- ':!website/' ':!appcast.xml' ':!windows/' ':!.github/workflows/windows*.yml' ':!linux/'

# Windows commits — the Windows app and its packaging
git log ${LAST_TAG:+"$LAST_TAG..HEAD"} --oneline --no-merges \
  -- windows/ .github/workflows/windows*.yml

# Linux commits — the Linux app (it also builds the shared windows/src/PopGuy.App sources)
git log ${LAST_TAG:+"$LAST_TAG..HEAD"} --oneline --no-merges -- linux/
```

Read the three outputs. Ignore commits that are **not app-facing**:

- Message starts with `release:`, `chore: bump`, or `release: appcast` (infrastructure).
- Conventional-commit scope is `website` — `feat(website):`, `fix(website):`, `chore(website):`, etc.
- After excluding `website/`, the leftover files are only incidental non-app paths (e.g. `.gitignore`).
  The `:!website/` pathspec is not enough on its own: a website commit that also touches
  `.gitignore` still appears in the log.
- macOS: only the macOS app (`macos/` app sources, resources and build config) is user-facing.
  Tests, `scripts/`, `docs/`, the root `README.md`/`CONTRIBUTING.md`, `.coding-friend/`,
  `.github/`, `website/`, and commits scoped `(windows)`, `(release)`, `(repo)` or `(website)`
  are not. With nothing user-facing for macOS, its section is the
  `No changes on macOS; this version ships with the Windows update.` entry (Step B3).
- Windows: only the app (`windows/src/`) and its packaging (`windows-release.yml`) are
  user-facing. Tests, `windows/scripts/`, `windows/tools/` and `windows/README.md` are not.
- Linux: the app (`linux/src/`, `linux/gnome-extension/`) and its packaging are user-facing, and
  so is a user-facing change in the shared `windows/src/PopGuy.App` or `windows/src/PopGuy.Core`
  sources (the Linux app links them). Tests, `linux/scripts/`, `linux/README.md` and the feed
  commits `chore(release): linux feed vX.Y.Z` are not.

**Website work never counts as a reason to bump or as changelog material.**
`website/` deploys independently via Pages. It does not belong in any changelog
(GitHub Release notes, Sparkle appcast notes) — the app's only changelogs since the website's
changelog modal (`ChangelogModal.jsx` + `changelog.js`) was removed in `5d522f3`
("simplify landing, actions, and docs pages"). The website has no release-notes
UI to update; the three `CHANGELOG.md` files are the sole source of truth now.

If **no platform** has user-facing app commits after filtering, stop with
`"No user-facing changes since $LAST_TAG — nothing to ship."`. If only some platforms have them,
the release still ships all three apps (every release carries every platform's assets, so the
website's and the updaters' links to the Latest release never break).

**Parity gate (blocks the release).** Every user-facing feature or fix must exist on macOS,
Windows **and** Linux before it ships. For each `feat`/`fix` in one platform's list, find its
equivalent in the other two lists (and in their code already on `main`).
Stop **before** bumping anything when one is missing, with
`"Parity gap: <feature> exists on <platform> only — implement it on <other platform> before releasing."`,
listing every gap. "Only one platform has user-facing commits" above is never an excuse for
a gap. The only exceptions, which do not stop the release:
- The user explicitly said, in this session or a durable rule, to skip that platform for it.
- The change cannot apply there: a quirk of one OS or one source app (e.g. a Cursor/AX
  positioning fix, a macOS TCC limit, a Windows UIA quirk, a GNOME Wayland limit) or an
  OS-specific API. Name it in the summary.
When in doubt whether it applies, treat it as a gap and stop.

### Step B2: Determine version bump level

Classify the filtered commits of **all three platforms together** (one version, one bump level),
using conventional commit prefixes:

| Commits | Level |
|---|---|
| Many new features (3+ distinct app-facing features), or any breaking change | MINOR (x.Y.0) |
| Anything else: 1–2 features, `fix:`, `perf:`, `refactor:`, `docs:`, `chore:`, `style:`, `test:` | PATCH (x.x.Z) |

Rules:
- **PATCH is the default and strongly preferred.** Choose MINOR only for **many** new
  features (3 or more distinct app-facing features) or a **breaking change**
  (`feat!:`/`fix!:`, a `BREAKING CHANGE:` footer, or a change that removes/alters existing
  behavior users rely on).
- Count **features**, not commits: several `feat:` commits for the same feature (plan phases,
  follow-up `fix:` on it) count as one. Model-list refreshes and new catalog entries are
  one feature each, not many. The same feature shipped on several platforms counts once.
- 1 or 2 new features with no breaking change → **PATCH** (e.g. v1.1.1 shipped one new option
  as a patch).
- `*(website):` commits do **not** count as `feat:` (or any other prefix) for the bump.
  A website-only `feat(website):` must never trigger a MINOR.
- **Never bump MAJOR on your own** — even for a redesign; use MINOR and mention in the final
  summary that it might deserve a MAJOR. MAJOR only when the user passes it in the hint.
- When in doubt between PATCH and MINOR → choose **PATCH**.

Get current version from project (the pbxproj is the reference; `ship.sh` checks that the
App csproj carries the same one):
```bash
grep "MARKETING_VERSION" macos/PopGuy.xcodeproj/project.pbxproj | head -1 | grep -oE '[0-9]+\.[0-9]+\.[0-9]+'
```

Compute the new version from current + bump level and print it (no confirmation — continue
straight to Step B3):
```
Current version : X.Y.Z (build N)
Bump            : MINOR / PATCH
New version     : X.Y+1.0 / X.Y.Z+1
```

### Step B3: Synthesize the changelogs

**Three outputs, one heading:** a `## [X.Y.Z] - YYYY-MM-DD` section in `macos/CHANGELOG.md`
and one with the **same heading** in `windows/CHANGELOG.md` and in `linux/CHANGELOG.md`.
`publish-release.sh` composes the GitHub Release body from all three (`## macOS` + the macOS
section, `## Windows` + the Windows section + the install notes, `## Linux` + the Linux section
+ the Linux install notes); the Sparkle appcast notes get the macOS section only.

Format: [Keep a Changelog](https://keepachangelog.com/) — technical but clear.
Grouped by Added / Changed / Fixed. Use the actual commit messages as source material
but rewrite them in clear prose (no conventional-commit prefixes, no ticket numbers).

```markdown
## [X.Y.Z] - YYYY-MM-DD

### Added
- <feature described from user perspective>

### Changed
- <behavioral change>

### Fixed
- <bug fix>
```

Only include sections that have entries. Omit empty sections. Each file describes only its
own platform's app.

A platform with **no user-facing change** still gets its section, with one entry:

```markdown
## [X.Y.Z] - YYYY-MM-DD

### Changed
- No changes on Windows; this version ships with the macOS update.
```

(or `No changes on macOS; this version ships with the Windows update.` in `macos/CHANGELOG.md`,
and `No changes on Linux; this version ships with the macOS and Windows updates.` in
`linux/CHANGELOG.md`; name the platforms that do have changes).

**Never mention `website/` changes in the changelogs.** Only app behavior the user sees after
they download or update. A landing-page redesign, docs restyle, or provider-logo tweak on the
site is not a release-note item — even when the same git range includes those commits.

**Never write install or SmartScreen notes in `windows/CHANGELOG.md`:** `publish-release.sh`
appends `windows/scripts/install-notes.md` to the release body itself. The same goes for
`linux/CHANGELOG.md` and `linux/scripts/install-notes.md`.

If `## [Unreleased]` in `macos/CHANGELOG.md` or `linux/CHANGELOG.md` already has entries, they
belong to this release: move them into the new section (leave `## [Unreleased]` empty) and add
any missing commits. Print the three final sections in the chat for the record, then continue —
do not wait for review.

### Step B4: Update files

**1. Update the changelogs** — prepend the new `## [X.Y.Z]` section after `## [Unreleased]` in
`macos/CHANGELOG.md` and `linux/CHANGELOG.md`, and above the previous version in
`windows/CHANGELOG.md`. Keep existing entries intact.

**2. Bump version** using the project script:
```bash
scripts/bump-version.sh X.Y.Z
```
This sets `MARKETING_VERSION` and increments `CURRENT_PROJECT_VERSION` in `project.pbxproj`,
and sets `<Version>` in the App csproj (the Linux app reads the same one). Verify the diff:
```bash
git diff macos/PopGuy.xcodeproj/project.pbxproj windows/src/PopGuy.App/PopGuy.App.csproj
```

### Step B5: Hand off to cf-ship

Proceed with the **standard cf-ship workflow** (verify → commit → push `main`).
Use `release: vX.Y.Z` as the commit message.

**Files to stage (by explicit path):**
- `macos/CHANGELOG.md`
- `windows/CHANGELOG.md`
- `linux/CHANGELOG.md`
- `macos/PopGuy.xcodeproj/project.pbxproj`
- `windows/src/PopGuy.App/PopGuy.App.csproj`

---

## After

Run the release **after** the `release: vX.Y.Z` commit is on `main` (Step B5 pushed it).
Prereqs (one-time): Developer ID cert in the login Keychain, the
`apple-notary` notarytool profile, Xcode 26+, Metal Toolchain, `gh` CLI authenticated with push
rights on the Homebrew tap `Coprimal/homebrew-tap` (`ship.sh` checks it before the tag push).
For Linux: the SSD `/Volumes/Thi2TB` mounted, the Linux build VMs in the registry, the feed key
(Keychain service `popguy-linux-update-key`) and the shared apt key (service
`coprimal-apt-signing-key`), and the `cloudflare` CLI signed in; `scripts/linux-leg.sh preflight`
checks them all before the tag.

### Step A0: Check the notary profile (before the tag push)

The notarytool Keychain profile is **`apple-notary`**, never the old `popguy-notary`. Check it
before `ship.sh`, because a bad profile fails only after the tag push and the 15-min archive,
and silently (the script exits right after "App icon compiled OK"):

```bash
xcrun notarytool history --keychain-profile apple-notary
```

On `HTTP status code: 401` stop **before** `ship.sh` and report it: the user re-stores the
app-specific password with `xcrun notarytool store-credentials apple-notary ...`. Never switch
to another profile on your own.

### Step A1: Ship (one command)

```bash
scripts/ship.sh
```

No prompts. It runs, in order:
1. **Checks** — clean tree for every release path (`macos`, `windows`, `linux`, `scripts`,
   `appcast.xml`, `LICENSE`, `windows-release.yml`), pbxproj `MARKETING_VERSION` == App csproj
   `<Version>`, the three changelogs have `## [X.Y.Z]`, branch `main`, tag `vX.Y.Z` absent on this
   Mac and on origin, `gh` authenticated, push rights on the Homebrew tap `Coprimal/homebrew-tap`.
   Then `scripts/linux-leg.sh preflight` and `scripts/linux-leg.sh lock vX.Y.Z` (the Linux lock;
   the first Linux release prints a "seed" line: the apt index is built from scratch). Their exit
   75 stops `ship.sh` before the tag (it exits 75 too) with "wait and re-run, or pass
   --no-linux": wait about 20 minutes and re-run `scripts/ship.sh` (see the top of Before). Any
   other failure of these two also stops it before the tag; nothing was tagged.
2. **Tag first** — creates the annotated tag `vX.Y.Z` at HEAD and pushes it. The push starts
   `windows-release.yml` on GitHub Actions (x64 and ARM64, in parallel with the Mac build), and
   `ship.sh` starts the Linux leg in the background (`linux-leg.sh start`: `buildvm.sh all package`
   of the tag's commit in the Linux build VMs, arm64 then amd64, log in
   `/Volumes/Thi2TB/vmpal-build/PopGuy/logs/vX.Y.Z.linux-leg.log`). The amd64 build runs through Rosetta and is slow:
   expect tens of minutes; it overlaps with the Mac and Windows builds.
3. `build-and-notarize.sh` — archive → Developer ID sign → notarize + staple → DMG
   (~15-25 min), then checks that HEAD and the release paths did not change meanwhile.
4. `windows/scripts/fetch-release.sh` — waits for the Windows run of the tag's commit, downloads
   both architectures' packages to `build/windows-release/X.Y.Z/` and checks each has its
   Setup.exe, Portable.zip, full nupkg and `releases.win-<arch>.json` naming this version.
   Then `linux-leg.sh finish vX.Y.Z` waits for the Linux leg (it may still be in the amd64
   build), checks the 5 files in `/Volumes/Thi2TB/vmpal-build/PopGuy/release/vX.Y.Z/` with
   `linux/scripts/release.sh --check`; `linux-leg.sh release` then frees the Linux lock and stops
   the build VMs.
5. `publish-release.sh --windows <dir> --linux /Volumes/Thi2TB/vmpal-build/PopGuy/release/vX.Y.Z <zip>`
   (non-interactive) — reuses the pushed tag only if it
   points at HEAD locally and on origin, creates the release as a **draft** with the zip and the
   composed notes, uploads the DMG, the Windows packages and the 5 Linux assets, then publishes
   it as **Latest**. Nothing is public until every asset is in place. It also writes the Sparkle
   notes file (macOS section only).
6. `publish-appcast.sh` — generates the appcast, commits + pushes `appcast.xml` (the push
   redeploys Pages, with the new version in the website header). It also syncs the old-feed
   mirror (`scripts/sync-feed-mirror.sh`), then waits (up to 10 min) until
   https://popguy.coprimal.dev/appcast.xml lists `/vX.Y.Z/`.
7. `linux/scripts/release.sh --publish vX.Y.Z` — checks the Linux files against the published
   release, publishes the two .debs to the apt repository (`apt-publish.sh`; the first Linux
   release builds the index from scratch, "seed mode", by itself), then renders, signs, commits
   (`chore(release): linux feed vX.Y.Z`) and pushes `linux/update-feed.json` and its `.sig` on
   `main` and waits (up to 20 min) until https://popguy.coprimal.dev/linux/update-feed.json serves
   X.Y.Z with a verifying signature. It runs before the cask, so a cask failure never leaves the
   Linux assets without apt or a feed.
8. `publish-cask.sh` — writes `Casks/popguy.rb` to the tap `Coprimal/homebrew-tap` (`brew install --cask coprimal/tap/popguy`) through
   the GitHub API, with the sha256 GitHub reports for the release DMG; does nothing when the tap
   already has it. The release is complete by then, so `ship.sh` never undoes anything here.

If Keychain prompts appear during notarization, appcast, feed or apt signing, click **Always Allow**.

`scripts/ship.sh --no-linux` (only when the user asked for it) skips every Linux step and writes
`/Volumes/Thi2TB/vmpal-build/PopGuy/release/vX.Y.Z.no-linux`, so `clean-local.sh` does not wait for
Linux assets; the release then has no Linux packages and the website's Linux links 404 until the
next release with Linux.

On a failure after the tag push, what to do depends on whether the release is already public:

- **Before `publish-release.sh` has published it** (a failed Windows CI run, notarization,
  `fetch-release.sh`, a failed Linux build or `linux-leg.sh finish` check, or the draft's upload
  or publish): report the failing job or step (for Linux, the log
  `/Volumes/Thi2TB/vmpal-build/PopGuy/logs/vX.Y.Z.linux-leg.log`; when the Linux build still
  runs, `ship.sh` first waits for it to end (not on Ctrl-C, which aborts it), then releases the
  Linux lock and keeps the Linux outputs; nothing Linux is published), run
  the printed undo so the tag does not dangle, and stop. Before any `gh release delete`, run
  `gh release view vX.Y.Z --json isDraft`: delete the release only when it is a draft
  (`"isDraft": true`); when no release exists, delete only the tag; when it says `false`, the
  release is public, so follow the next bullet instead. Do not resume the draft with the
  printed `--clobber` upload (its hint lists the 5 Linux assets too). The `release: vX.Y.Z`
  commit stays on `main`; a later `ship.sh` run tags it again.
- **After `publish-release.sh` has published it** (`ship.sh` says the release is published but
  the appcast step did not finish: appcast commit/push, old-feed mirror sync, Pages deploy or
  feed check): the macOS zip and DMG, the Windows installers and the Velopack feed, and the 5
  Linux assets are already public. The only automatic action is **one** re-run of
  `scripts/publish-appcast.sh build/export/PopGuy-X.Y.Z.zip` (safe to re-run: it commits only
  when `appcast.xml` changed, retries the push and the mirror sync, and waits for the live
  feed again); if it fails again, stop and report the error it prints. When it succeeds, the
  Linux step and the cask never ran: run **one** `linux/scripts/release.sh --publish vX.Y.Z`
  (next bullet), then the cask re-run (last bullet).
  **Never delete a published release or its tag**, even though `ship.sh` also prints the full
  undo: that one is for a human deciding to pull a bad release.
- **Only the Linux step failed** (`ship.sh` says the release and appcast are out but the Linux
  step (`linux/scripts/release.sh --publish`) did not finish: apt publish, feed signing, the feed
  commit/push, the Pages deploy or the up-to-20-min feed wait): the Linux assets are already on
  the release. **One** re-run of `linux/scripts/release.sh --publish vX.Y.Z` (idempotent: it
  skips what is done and waits for the live feed again), then the cask re-run below (the cask
  comes after the Linux step, so it never ran); if it fails again, stop and report its error. Never add `--republish` on your
  own: it is for a human re-publishing a pulled feed.
- **Only the Homebrew cask failed** (`ship.sh` says the release and appcast are out but the cask
  was not updated): **one** re-run of `GH_REPO=Coprimal/PopGuy scripts/publish-cask.sh X.Y.Z` (safe to re-run, needs
  no local file); if it fails again, stop and report its error. Check the cask before the summary
  with `gh api repos/Coprimal/homebrew-tap/contents/Casks/popguy.rb --jq .content | base64 -D | grep -qF 'version "X.Y.Z"'`.
  Before the next release, if that check fails for the last shipped version (a fetched file with
  another version, or a 404), run the same command first; any other `gh api` failure is a stop.

### Step A1b: Delete this Mac's orphan builds

Last, once the release (with its 5 Linux assets), the live feed and the cask are all out (the
script refuses otherwise), delete the builds that pile up on this Mac and in the Linux build VMs.
Never run it after a failed or partial release.

```bash
scripts/clean-local.sh
```

It deletes `build/windows-release/<v>` of every version but this one, `build/appcast-archives/`,
`build/export/dmg-stage`, `build/export/PopGuy.app`, `build/ship-*.log` and stale `PopGuy-*`
DerivedData folders (their `WorkspacePath` is gone), and on the SSD
`/Volumes/Thi2TB/vmpal-build/PopGuy/` the older `release/v*`, every `release/test-*` and
`publish/`. When the Linux lock is free it also empties both Linux build VMs' build output
(`buildvm.sh <arm64|amd64> clean`, lock taken as `clean-vX.Y.Z` and released on exit); a held
lock only skips that part. It keeps `build/PopGuy.xcarchive`, this version's zip, DMG and notes,
`release/vX.Y.Z` on the SSD, and the main checkout's DerivedData. A failure here is reported in
the summary, never a reason to touch the release. Report the size lines it prints.

### Step A2: Print summary

```
Shipped PopGuy vX.Y.Z — one release, Latest:
  https://github.com/Coprimal/PopGuy/releases/tag/vX.Y.Z
  macOS   — notarized zip + DMG (or: no changes, ships with the Windows update)
            Appcast: https://popguy.coprimal.dev/appcast.xml
            Homebrew: brew install --cask coprimal/tap/popguy
  Windows — Setup.exe + Portable.zip for x64 and ARM64 (or: no changes, ships with the macOS update)
  Linux: published (AppImage + .deb, x64 + arm64, apt)  (or: skipped with --no-linux)
            Feed: https://popguy.coprimal.dev/linux/update-feed.json
            apt: https://apt.coprimal.dev/popguy/
  This Mac — orphan builds deleted: build/ {before} MB → {after} MB, SSD {before} MB → {after} MB
```

---

## Rules

- **No questions** — the whole flow runs without asking the user (see the top of Before).
- **Never create a PR** — releases go straight to `main`.
- **Never auto-bump MAJOR** — MAJOR only when the user passes it in the hint.
- **Prefer PATCH** — MINOR only for 3+ distinct new features or a breaking change.
- **One version, one release** — the three apps always ship together under `vX.Y.Z`, published as
  *Latest* with every platform's assets (the website's and README's `/releases/latest` links and
  the Windows and Linux updaters depend on it). Never publish the draft without the Windows packages: a
  Velopack feed needs its nupkg in the same release.
- **Release from this Mac with `ship.sh`** — never pre-create or push the tag yourself; `ship.sh`
  tags the version-bumped commit at HEAD, and that tag push is what starts the Windows build.
- **Never push tags before committing** — the tag must point to the `release: vX.Y.Z` commit on `main`.
- **Never force past a failure** — no `--force`, no `--clobber`, and never re-tag another commit
  to get a release through. Stop and report instead (see Step A1 for the only undo allowed).
- **Never delete a published release or its tag** — an autonomous run may delete only an
  unpublished draft and the tag of a release that was never published (Step A1).
- **DMG is auto-uploaded** — `publish-release.sh` uploads both zip and DMG. If the DMG is
  missing it prints a warning with the manual command.
- **Website changes never go in release notes** — ignore `website/` and
  `*(website):` commits for bump classification and the changelogs. The website
  has had no release-notes UI since `5d522f3` removed its changelog modal.
- **Always print the three changelog sections** in the chat (Step B3) — for the record, not for review.
- **Verify the archive after pbxproj changes** — a normal build can pass while `archive` fails
  (e.g. the MLX bundle symlink → `cp -RL` fix). Only `xcodebuild archive` catches it.
- **If a step is unclear, pick the most conservative option and continue** (e.g. PATCH over
  MINOR). Mention the choice in the final summary, then update this SKILL.md to encode it so
  the same doubt never comes up again.
- **Only commit these files per release:** `macos/CHANGELOG.md`, `windows/CHANGELOG.md`,
  `linux/CHANGELOG.md`, `macos/PopGuy.xcodeproj/project.pbxproj`,
  `windows/src/PopGuy.App/PopGuy.App.csproj` (and `appcast.xml`, which `publish-appcast.sh`
  commits, and `linux/update-feed.json` + `linux/update-feed.json.sig`, which
  `linux/scripts/release.sh --publish` commits; `publish-cask.sh` commits only to the tap
  `Coprimal/homebrew-tap`). Never stage build artifacts
  (`build/export/`, `build/windows-release/`), secrets, or `ExportOptions.plist`.
- **Linux release builds only in the Linux build VMs**, through `ship.sh`'s Linux leg — never on
  this Mac, in OrbStack, in a test VM or on GitHub Actions. Never write VM names or ids anywhere.
- **Windows release builds only on GitHub Actions** (until the local release leg lands) — never `vpk`/release
  `dotnet publish` on this Mac or in a VM; dev builds use `windows/scripts/vm-build.sh`.
- **Windows is not code-signed** (no Azure Trusted Signing outside the US/Canada): every release
  body carries the SmartScreen note from `windows/scripts/install-notes.md`, which
  `publish-release.sh --windows` appends. Never remove it while unsigned.
