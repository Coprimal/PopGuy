# Changelog

All notable changes to PopGuy for Windows are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). From 1.4.0, macOS and Windows share one version and one
GitHub release: each version has a section here and one with the same `## [X.Y.Z] - YYYY-MM-DD` heading in
`macos/CHANGELOG.md`, and `scripts/publish-release.sh` puts both in the release body (this one under `## Windows`).
Before 1.4.0 Windows had its own versions (0.1.0).

## [Unreleased]

## [1.5.7] - 2026-12-21

### Changed
- No changes on Windows; this version ships with the Linux update.

## [1.5.6] - 2026-12-21

### Fixed
- The built-in Look up action was named "Dictionary" in the Settings → Actions list; it now has the same name as everywhere else.

## [1.5.5] - 2026-12-18

### Fixed
- WeChat: selecting text in a message bubble now shows the toolbar and captures the text, by reading the selection with a synthetic copy (the clipboard is restored afterwards).

## [1.5.4] - 2026-12-15

### Fixed
- OpenRouter: on an account that has never bought credits (or has none left), a new key now starts on the free model router (`openrouter/free`) instead of a paid model that always failed with "HTTP 402: Out of credits". Existing actions keep their model; set it to `openrouter/free` in Settings → Actions if you already saved a key.
- OpenRouter requests now ask for at most 4,096 output tokens, so a small credit balance is enough for paid models.

## [1.5.3] - 2026-12-14

### Added
- Diagnostics log: PopGuy now keeps a local log of errors (failed AI requests, text capture problems, hotkey and clipboard issues, cloud speech failures). About has a new section to view it and export it for a bug report. The log stays on your PC and is never sent anywhere.
- Settings: the model field now has fuzzy search over the loaded models list, so you can find a model by typing part of its name.

### Fixed
- OpenRouter API keys are now verified against the key endpoint, so valid keys are no longer rejected.
- Gemini now defaults to a free-tier model.

## [1.5.2] - 2026-12-11

### Changed
- No changes on Windows; this version ships with the macOS update.

## [1.5.1] - 2026-12-10

### Added
- Library: a new "Summarize" AI preset you can add as an action.

### Changed
- The first AI provider you set up (during onboarding or in Settings → Providers) now becomes the provider and model of every AI action still pointing at a provider that is not set up, so actions work right after you add a key. Installs that already saved a key get the same one-time fix at launch.

### Fixed
- Dictionary: when a dictionary provider is offline, the lookup now falls back to Free Dictionary API instead of failing with an error, and Free Dictionary API returns Vietnamese and other definition languages through translations.
- Dictionary: a long pronunciation area no longer pushes the result off screen; it is capped in height and scrolls.
- Select all (Ctrl+A) on a web page now shows the toolbar, including pages whose focused web container exposes no text pattern.
- Icons that showed as empty boxes on PCs with the Segoe MDL2 Assets font (the result window drag handle, Ignore and a few more) now draw correctly.

## [1.5.0] - 2026-12-09

### Added
- Results can start with the text you selected, on up to two lines; hover it to see more (very long selections are shortened). Turn it on with "Show selected text" in Settings → Appearance.
- Theme: Settings → Appearance → Theme makes PopGuy follow the system, or always use Light or Dark, in every window.
- Follow-up: the Follow-up button on an AI or translation result opens the result in its own window, where you keep working on it. Type an instruction (Enter sends, Shift+Enter adds a line) or run up to 5 action buttons on the latest answer; each answer has Copy and Put back (pastes into the app you selected the text in), and a Diff/Text switch when it rewrote the text (a new answer shows Diff, unless you last picked Text or the original result had no switch, as with a translation). Put back closes the window at once; closing it with Esc, a click outside or a new selection asks first: Discard, Keep or Pin (a pinned window stays until you close it). Several windows can be open at once. The window has no title bar: drag the handle at its top left (or the bar beside it) to move it.
- Settings → Follow-up: turn Follow-up on or off, choose what an instruction sends ("Last message only" or "Full conversation"), the model for typed instructions ("Same as Prompt" or your own; never DeepL or Google Translate) and the window's action buttons.
- History: follow-up turns are saved with the original record, which gets a "Follow-up" badge and lists each turn under the original output.
- Pin: the Pin button on an AI or translation result keeps the result open in its own window until you close it with its X button (Esc, clicks outside and new selections leave it alone), so you can keep several results on screen while you work. The window is sized to the result, and its Follow-up button beside Copy opens the instruction box (hidden while Follow-up is off). The window's pin button pins or unpins it; Put back shows only while it is unpinned. Pinning a result leaves your keyboard in the app you were typing in. New windows open slightly offset from the last one.
- Settings → Providers: "Load models" fetches the model list straight from the provider (OpenAI, Anthropic, Ollama / LM Studio, Custom and the others) and shows it as an "N models" menu, replacing the built-in curated lists. You can still type any model id by hand.

### Changed
- The Follow-up window replaces Refine: the toolbar's inline Refine instruction field is gone. Regenerate is unchanged.
- The Diff/Text switch on results is now a capsule track with a sliding thumb.


## [1.4.17] - 2026-12-02

### Added
- History: expanding or collapsing a record now animates.

### Changed
- Toolbar panel: icon-only buttons (Copy, Edit, Regenerate, Refine) are round and labelled buttons (Paste back, Cancel, Stop, Listen) are capsules, all the same height.
- History: the Input text is set apart as a quote and the Output sits in a filled box.

## [1.4.16] - 2026-12-02

### Changed
- No changes on Windows; this version ships with the macOS update.

## [1.4.15] - 2026-11-26

### Added
- Terminal Composer: typing `/` at the start of a prompt (Claude Code) or `$` (Codex) now lists your commands and skills, including the skills synced from claude.ai; Up/Down, Return, Tab or a click inserts one and Esc closes the list.
- Terminal Composer: a strip above the footer previews the images in your text. Pasted images show as short `[Pasted image #N]` badges (the full path goes back to the terminal when you press Done) and appear as thumbnails with the same name in a small ribbon; images mentioned with `@` get a thumbnail, and Claude Code's own `[Image #N]` gets a chip. Click one to view it larger, hover and click the x to remove it (Ctrl+Z brings it back).
- Terminal Composer: hovering an image in the strip or a badge in the text shows its full path.

## [1.4.14] - 2026-11-20

### Fixed
- AI actions: the selected text is now kept apart from the prompt instructions, so a selection that contains instructions or looks like a command is processed as text instead of being obeyed.

## [1.4.13] - 2026-11-19

### Added
- Terminal Composer: Tab indents a Markdown list item one level and Shift+Tab outdents it; Backspace right after the marker of a nested item outdents it too, so you can write nested lists and step back out without deleting the marker.
- Terminal Composer: pasting an image (a screenshot or a browser's "Copy Image") or copying image files inserts an `@path` mention. Claude Code and Gemini CLI attach the image when you submit the prompt, so images no longer get lost on the way back from the composer.

## [1.4.12] - 2026-11-18

### Changed
- PopGuy moved to the Coprimal organization: the project now lives at github.com/Coprimal/PopGuy and the website at popguy.coprimal.dev. About shows Coprimal, coprimal.dev and contact@coprimal.dev. Updates come from the Coprimal/PopGuy releases; older versions keep updating as before.

## [1.4.11] - 2026-11-11

### Added
- When a new version is ready, the tray icon gets a small green download badge, as on macOS.

## [1.4.10] - 2026-11-08

### Added
- Emoji picker: press Ctrl+; in any text field to open a small picker at the text cursor. Search emoji and symbols (English, Vietnamese, French and Spanish), browse by category, pick a skin tone and see your most used emoji first. Enter or a click types the emoji into the app you were in; if that isn't possible (an app running as administrator, or one that lost the focus) it is copied instead. It never opens in password fields and never types into remote sessions. Off by default: turn it on in Settings → Emoji or in the tray menu, where you can also change the shortcut. Country flags are hidden because Windows draws them as letters.
- An "Emoji picker" step in the Setup Guide.
- Composer: Enter continues a Markdown list and Backspace removes an empty bullet.
- A step in the Setup Guide that offers the Terminal Composer (off by default).

### Changed
- The tray menu no longer has "Setup Guide" (it is still in Settings → General) and has an "Emoji Picker" switch.

## [1.4.9] - 2026-11-07

### Added
- Terminal Composer: write long prompts for terminal tools in a PopGuy window. Claude Code (Ctrl+G), Codex, Gemini CLI, git and PowerShell open it as their editor through the new `popguy-edit` command. Done sends the text back to the terminal, Cancel or Esc keeps the original, and drafts are autosaved.
- Simple Markdown in the composer: headings are bold, including the `#`.
- Compose shortcut (default Ctrl+Alt+Shift+E): opens an empty composer from any app and pastes the result into the app you were in, or copies it when pasting isn't possible (elevated, remote or non-terminal targets).
- A "Composer" page in Settings with the on/off switch, the shortcut, the command install, the VISUAL editor variable and copyable snippets for PowerShell, Claude Code and git.
- A "More actions" connector between the toolbar and the More card in the Actions preview.

### Changed
- General, Triggers and Appearance now use tabs like the Ignore page.
- The Settings window opens smaller by default and has a larger minimum size.
- Settings captions and row buttons are larger, and each group's description now sits above its card.

## [1.4.8] - 2026-11-05

### Changed
- No changes on Windows; this version ships with the macOS update.

## [1.4.7] - 2026-11-05

### Added

- Settings → Providers → Local AI warns that small local models may answer the selected text instead of processing it.
- Settings → Actions notes that a custom prompt replaces the default prompt.

### Changed

- Settings → Providers → Local AI lists models from least to most RAM needed.
- The Settings window opens larger by default.
- "Preserve & render formatting" moved from Appearance to General.

### Fixed

- Small local models no longer answer a selected question instead of improving or translating it.

## [1.4.6] - 2026-11-04

### Added

- Press Enter on a result to paste it back into the source app. Choose what Enter does (and its fallback) in Settings → General.

### Changed

- The Edit button on a result is now icon-only, and Cancel is inset for a cleaner toolbar.

### Fixed

- Holding Enter now runs the action once, on key release, so the keystroke never reaches the source app.

## [1.4.5] - 2026-11-02

### Fixed

- The toolbar now appears when you select text with the keyboard (for example Shift+Arrow or Ctrl+A), closes when you press Esc, and closes when the keyboard selection is cleared.

## [1.4.4] - 2026-11-02

### Added

- New "Show logo only" option, in Settings → Appearance and in the tray menu. When it is on, selecting text or pressing the show-toolbar shortcut shows only the PopGuy logo next to the pointer, so the toolbar no longer pops up over every selection. Click the logo to open the full toolbar, which expands out of the logo (to the left when there is no room on the right); with the Menu toolbar style, the menu opens in place of the logo. Action shortcuts and screen text capture still open the full toolbar right away.

### Changed

- The tray menu items Settings, History, About PopGuy, Setup Guide and Check for Updates no longer end in "…".

## [1.4.3] - 2026-11-02

### Added

- Toolbar style: Menu. Settings → Appearance can show the toolbar as a list like a context menu, with an icon and a label for each action. Hovering "More actions" opens the extra actions beside it. The menu opens away from the screen edges, and picking an action shows the usual toolbar with the result. Action shortcuts and screen text capture still open the usual toolbar.

## [1.4.2] - 2026-11-02

### Changed

- No changes on Windows; this version ships with the macOS update.

## [1.4.1] - 2026-11-02

### Added

- Settings → Ignore has two new toggles, "Show "Ignore this app" button on toolbar" and "Show "Ignore this site" button on toolbar". Turning one off hides that button on the toolbar while its ignored list keeps working. Before, the only way to hide a button was to turn off Ignored Apps or Ignored Domains, which also stopped the feature.

## [1.4.0] - 2026-10-28

### Changed

- PopGuy for Windows now shares its version and its GitHub release with the macOS app, so each release carries the
  installer and the portable zip for x64 and ARM64. Update checks read these shared releases.
- Copies installed from 0.1.0 do not update to 1.4.0 by themselves: install 1.4.0 once from the latest release (your
  settings, history and API keys are kept); later versions update automatically.

## [0.1.0]

### Added

- First release of PopGuy for Windows 11 (x64 and ARM64): select text in any app and a floating toolbar offers AI
  actions (Improve, Shorten, Proofread, Translate, Prompt), Speak, Look up and your own custom actions.
- Triggers: Ctrl+C+C, show on text selection, double-click, global shortcuts, and Screen Text Capture (OCR).
- Providers: OpenAI, Anthropic, Gemini, GLM, OpenRouter, Ollama / LM Studio, custom OpenAI-compatible endpoints,
  DeepL, Google Translate, the Claude, Codex and Gemini CLIs, and local models that run on your PC.
- Settings for actions, providers, triggers, appearance, ignored apps and sites, history and the action library,
  plus a first-run setup guide.
- Updates through Velopack: PopGuy checks GitHub once a day and restarts into a new version when you choose.
- A portable zip for each architecture next to the installer: unzip it anywhere and run `PopGuy.exe`.
