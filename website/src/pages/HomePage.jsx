import {
  ArrowRight,
  BookOpen,
  Cloud,
  Cpu,
  EyeOff,
  KeyRound,
  Languages,
  MousePointer2,
  ShieldCheck,
  SquareTerminal,
  TextSelect,
  UserX,
  Volume2,
  Zap
} from "lucide-react";
import { Link } from "react-router-dom";
import { Downloads } from "../components/Downloads";
import { ComposerDemo } from "../components/demo/ComposerDemo";
import { HeroDemo } from "../components/demo/HeroDemo";
import {
  CustomScene,
  EmojiScene,
  FollowUpScene,
  HistoryScene,
  HotkeyScene,
  ImproveScene,
  LookupScene,
  OcrScene,
  PinScene,
  PlatformScene,
  SpeakScene,
  TranslateScene
} from "../components/demo/Scenes";
import { libraryPresets, libraryStats } from "../data/actionLibrary";

const steps = [
  {
    Icon: TextSelect,
    title: "Select",
    text: "Select text in any app, or capture text from the screen."
  },
  {
    Icon: MousePointer2,
    title: "Pick",
    text: "Pick an action from the toolbar that pops up."
  },
  {
    Icon: Zap,
    title: "Done",
    text: "Paste the result back, or copy it."
  }
];

// Bento grid: `size` is the column span on wide screens (of 6).
const features = [
  {
    size: 4,
    title: "Improve, with an inline diff",
    text: "Rewrite for clarity and see every change in green and red before it lands. Your text never changes until you accept.",
    Scene: ImproveScene
  },
  {
    size: 2,
    title: "Translate",
    text: "DeepL, Google Translate, or any AI model.",
    Scene: TranslateScene
  },
  {
    size: 3,
    tall: true,
    title: "Follow-up",
    text: "Keep working on a result in its own window. Ask for a change or run another action, then put the answer back.",
    Scene: FollowUpScene
  },
  {
    size: 3,
    tall: true,
    title: "Pin",
    text: "Pin a result to keep it on screen while you work. Pin as many as you like; each stays until you close it.",
    Scene: PinScene
  },
  {
    size: 2,
    title: "Custom actions",
    text: "Your own prompts, URLs, scripts, and Shortcuts.",
    Scene: CustomScene
  },
  {
    size: 2,
    title: "Hotkeys",
    text: "Run any action from the keyboard. Cmd+C+C improves the selection.",
    Scene: HotkeyScene
  },
  {
    size: 2,
    title: "Speech",
    text: "Hear the selected text, with system or cloud voices.",
    Scene: SpeakScene
  },
  {
    size: 2,
    title: "Screen text",
    text: "Grab text from anywhere on screen, even inside images.",
    Scene: OcrScene
  },
  {
    size: 2,
    title: "Dictionary",
    text: "Look up any word without leaving what you read.",
    Scene: LookupScene
  },
  {
    size: 2,
    title: "Emoji picker",
    text: "Press Cmd+; (Ctrl+; on Windows) to search and insert emoji and symbols anywhere.",
    Scene: EmojiScene
  },
  {
    size: 3,
    title: "History",
    text: "Reuse recent results. Kept on your computer, and you can turn it off.",
    Scene: HistoryScene
  },
  {
    size: 3,
    title: "Mac and PC",
    text: "The same toolbar, actions, and providers on macOS, Windows, and Linux. Actions move between them as JSON.",
    Scene: PlatformScene
  }
];

function ComposerSection() {
  return (
    <section className="section container" id="composer" aria-labelledby="composer-title">
      <div className="section-head reveal">
        <p className="kicker">Composer</p>
        <h2 id="composer-title">Long prompts deserve a real editor</h2>
        <p>
          Writing a long prompt in a terminal is cramped. Press Ctrl+G in Claude Code, Codex, or Gemini CLI and keep
          writing in a PopGuy window, then send it back with one shortcut.
        </p>
      </div>
      <div className="reveal">
        <ComposerDemo />
      </div>
      <p className="composer-note">
        Works with Claude Code, Codex, Gemini CLI, and git on macOS, Windows, and Linux. Turn it on in Settings → Composer.
      </p>
    </section>
  );
}

const providers = [
  {
    Icon: Cloud,
    title: "AI",
    items: ["OpenAI", "Anthropic", "Gemini", "OpenRouter", "GLM", "Any OpenAI-compatible API"]
  },
  {
    Icon: Cpu,
    title: "Local models",
    items: ["MLX on Mac", "llama.cpp on Windows", "Ollama", "LM Studio"],
    note: "Your text never leaves your computer."
  },
  {
    Icon: SquareTerminal,
    title: "CLI",
    items: ["Claude", "Codex", "Gemini CLI"],
    note: "Uses your subscription. No API key needed."
  },
  { Icon: Languages, title: "Translate", items: ["DeepL", "Google Translate"] },
  { Icon: Volume2, title: "Speech", items: ["System voices", "Google Cloud TTS", "Azure Speech"] },
  { Icon: BookOpen, title: "Dictionary", items: ["macOS Dictionary (Mac)", "Wiktionary", "and more"] }
];

const promises = [
  { Icon: UserX, text: "No account, no sign-up." },
  { Icon: EyeOff, text: "No analytics, telemetry, or tracking in the app." },
  { Icon: ShieldCheck, text: "Text leaves your computer only when you run an action, and only to the provider you picked." },
  { Icon: KeyRound, text: "API keys stay in the system keychain." }
];

function LibraryMarquee() {
  const half = Math.ceil(libraryPresets.length / 2);
  const rows = [libraryPresets.slice(0, half), libraryPresets.slice(half)];
  return (
    <div className="marquee scene" aria-hidden="true">
      {rows.map((row, rowIndex) => (
        <div key={rowIndex} className={`marquee__row ${rowIndex ? "marquee__row--reverse" : ""}`}>
          {[...row, ...row].map((preset, index) => {
            const Icon = preset.icon;
            return (
              <span key={`${preset.id}-${index}`} className="preset-chip">
                <Icon aria-hidden="true" />
                {preset.name}
              </span>
            );
          })}
        </div>
      ))}
    </div>
  );
}

export function HomePage() {
  return (
    <main className="home">
      <section className="hero" id="download" aria-labelledby="hero-title">
        <div className="hero__bg" aria-hidden="true" />
        <div className="container hero__grid">
          <div className="hero__copy">
            <p className="eyebrow">
              <span className="eyebrow__dot" />
              Free and open source · macOS, Windows &amp; Linux
            </p>
            <h1 id="hero-title">
              A guy pops up from your selected text with <span className="magic">magic</span>.
            </h1>
            <p className="lead">
              Select text in any app on your Mac or PC, pick an action, and get the result right there.
            </p>
            <Downloads />
          </div>
          <div className="hero__visual">
            <img className="hero__mascot" src="/mascot.png" alt="" width="160" height="160" />
            <span className="sparkle sparkle--1" aria-hidden="true" />
            <span className="sparkle sparkle--2" aria-hidden="true" />
            <span className="sparkle sparkle--3" aria-hidden="true" />
            <HeroDemo />
          </div>
        </div>
      </section>

      <section className="section container" aria-labelledby="how-title">
        <div className="section-head reveal">
          <p className="kicker">How it works</p>
          <h2 id="how-title">Three steps, zero app switching</h2>
        </div>
        <ol className="flow scene">
          {steps.map(({ Icon, title, text }, index) => (
            <li key={title} className="flow__step reveal" style={{ "--d": index }}>
              <span className="flow__icon"><Icon aria-hidden="true" /></span>
              <span className="flow__num">{index + 1}</span>
              <h3>{title}</h3>
              <p>{text}</p>
            </li>
          ))}
        </ol>
      </section>

      <section className="section container" id="features" aria-labelledby="features-title">
        <div className="section-head reveal">
          <p className="kicker">Features</p>
          <h2 id="features-title">Everything happens where your text is</h2>
          <p>
            One small toolbar, many tricks. Use the built-in actions or <Link to="/actions">make your own</Link>.
          </p>
        </div>
        <div className="bento">
          {features.map(({ size, tall, title, text, Scene }) => (
            <article key={title} className={`bento__card bento__card--${size} ${tall ? "bento__card--tall" : ""} reveal`}>
              <div className="bento__visual">
                <Scene />
              </div>
              <h3>{title}</h3>
              <p>{text}</p>
            </article>
          ))}
        </div>
      </section>

      <ComposerSection />

      <section className="section container" aria-labelledby="providers-title">
        <div className="section-head reveal">
          <p className="kicker">Providers</p>
          <h2 id="providers-title">Bring the brain you like</h2>
          <p>Every action picks its own provider and model. Mix cloud, local, and your CLI subscription.</p>
        </div>
        <div className="signal scene reveal" aria-hidden="true">
          <span className="signal__node">Your text</span>
          <span className="signal__wire"><i /></span>
          <span className="signal__node signal__node--accent">The provider you pick</span>
          <span className="signal__wire"><i /></span>
          <span className="signal__node">Result, in place</span>
        </div>
        <div className="providers">
          {providers.map(({ Icon, title, items, note }) => (
            <div key={title} className="provider-card reveal">
              <h3><Icon aria-hidden="true" />{title}</h3>
              <ul>
                {items.map((item) => <li key={item}>{item}</li>)}
              </ul>
              {note ? <p className="provider-card__note">{note}</p> : null}
            </div>
          ))}
        </div>
      </section>

      <section className="section container" aria-labelledby="privacy-title">
        <div className="privacy-band reveal">
          <div className="privacy-band__copy">
            <p className="kicker kicker--light">Privacy</p>
            <h2 id="privacy-title">Your text stays yours</h2>
            <ul>
              {promises.map(({ Icon, text }) => (
                <li key={text}><Icon aria-hidden="true" />{text}</li>
              ))}
            </ul>
            <Link className="text-link text-link--light" to="/privacy">
              Read the privacy policy <ArrowRight aria-hidden="true" />
            </Link>
          </div>
          <div className="privacy-band__art" aria-hidden="true">
            <div className="vault scene">
              <span className="vault__ring vault__ring--1" />
              <span className="vault__ring vault__ring--2" />
              <img src="/mascot.png" alt="" />
              <span className="vault__lock"><ShieldCheck /></span>
            </div>
          </div>
        </div>
      </section>

      <section className="section" aria-labelledby="library-title">
        <div className="container section-head reveal">
          <p className="kicker">Action library</p>
          <h2 id="library-title">{libraryStats.total} ready-made actions, one click away</h2>
          <p>
            Search engines, maps, AI chats, text tools, developer helpers, and your favorite apps. Install them from the
            app, or import PopClip extensions.
          </p>
        </div>
        <LibraryMarquee />
        <div className="container center">
          <Link className="text-link" to="/actions">
            Browse all actions <ArrowRight aria-hidden="true" />
          </Link>
        </div>
      </section>

      <section className="section container" aria-labelledby="video-title">
        <div className="section-head reveal">
          <p className="kicker">Demo</p>
          <h2 id="video-title">See it in action</h2>
        </div>
        <div className="video-frame reveal">
          <iframe
            src="https://www.youtube-nocookie.com/embed/-ctYYSC4bWM?rel=0"
            title="PopGuy Demo"
            loading="lazy"
            allow="accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share"
            referrerPolicy="strict-origin-when-cross-origin"
            allowFullScreen
          />
        </div>
      </section>

      <section className="section container" aria-labelledby="cta-title">
        <div className="cta scene reveal">
          <img className="cta__mascot" src="/mascot.png" alt="" width="120" height="120" />
          <h2 id="cta-title">Select something. He'll pop up.</h2>
          <p>Free, open source, and no account needed.</p>
          <Downloads tone="inverse" />
        </div>
      </section>

      <section className="more-apps section--tight" id="more-apps" aria-labelledby="more-apps-title">
        <div className="container center">
          <h2 id="more-apps-title">More apps from Coprimal</h2>
          <ul className="more-apps__list">
            {/* more-apps:start */}
          <li><a className="more-apps__item" href="https://flypad.coprimal.dev" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/flypad.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>FlyPad</strong>A floating scratchpad for code and Markdown, one click away.</span></a></li>
          <li><a className="more-apps__item" href="https://histq.coprimal.dev" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/histq.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>Histq</strong>A fast, native git client for macOS with a clear commit graph.</span></a></li>
          <li><a className="more-apps__item" href="https://dblore.coprimal.dev" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/dblore.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>Dblore</strong>A macOS database client with notebooks and a SQL editor.</span></a></li>
          <li><a className="more-apps__item" href="https://dotlore.coprimal.dev" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/dotlore.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>Dotlore</strong>Syncs your git-ignored AI-agent files between your Macs.</span></a></li>
          <li><a className="more-apps__item" href="https://echodiar.coprimal.dev" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/echodiar.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>EchoDiar</strong>Records meetings and audio, transcribes on your device, shows who said what.</span></a></li>
          <li><a className="more-apps__item" href="https://memlore.app" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/memlore.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>Memlore</strong>A private, cross-platform journal with optional AI.</span></a></li>
          <li><a className="more-apps__item" href="https://xpense.coprimal.dev" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/xpense.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>Xpense</strong>Splits shared costs for a trip or a household, right in your browser.</span></a></li>
          <li><a className="more-apps__item" href="https://localchat.coprimal.dev" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/localchat.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>LocalChat</strong>Chat with everyone on your Wi-Fi, no internet needed.</span></a></li>
          <li><a className="more-apps__item" href="https://cf.coprimal.dev" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/coding-friend.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>Coding Friend</strong>Makes your AI coding agent work like a disciplined engineer.</span></a></li>
          <li><a className="more-apps__item" href="https://github.com/Coprimal/face-grouper" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/face-grouper.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>face-grouper</strong>Sorts photos and videos into one folder per person, offline.</span></a></li>
          <li><a className="more-apps__item" href="https://github.com/Coprimal/CmdTab" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/cmdtab.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>CmdTab</strong>Switch between windows instead of apps with Cmd Tab.</span></a></li>
          <li><a className="more-apps__item" href="https://github.com/Coprimal/SimpleMapper" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/simplemapper.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>SimpleMapper</strong>Remaps any key to any other, a light Karabiner-Elements alternative.</span></a></li>
          <li><a className="more-apps__item" href="https://github.com/Coprimal/OpenDisplay" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/opendisplay.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>OpenDisplay</strong>Sharp HiDPI sizes for external displays, with every screen control in the menu bar.</span></a></li>
          <li><a className="more-apps__item" href="https://github.com/Coprimal/FastMoji" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/fastmoji.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>FastMoji</strong>Inserts emoji anywhere: type ::smile or press Cmd ;.</span></a></li>
          <li><a className="more-apps__item" href="https://github.com/Coprimal/SegDown" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/segdown.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>SegDown</strong>Downloads a whole video, or only the time ranges you mark.</span></a></li>
          <li><a className="more-apps__item" href="https://github.com/Coprimal/quick-clear-chrome" target="_blank" rel="noopener"><img src="https://coprimal.dev/assets/apps/quick-clear.png" width="40" height="40" alt="" loading="lazy" /><span className="more-apps__tip" role="tooltip"><strong>Quick Clear</strong>Clears browsing history, downloads and site data in one click.</span></a></li>
            {/* more-apps:end */}
          </ul>
        </div>
      </section>
    </main>
  );
}
