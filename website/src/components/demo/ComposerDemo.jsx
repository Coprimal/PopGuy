import { useEffect, useRef, useState } from "react";
import { prefersReducedMotion, useInView } from "./motion";

/**
 * The Composer story as one script, told by the text it types: a line in Claude Code, Ctrl+G opens it in PopGuy's
 * Composer, more lines and a pasted screenshot there, Done sends them back (the screenshot as an @path mention, which
 * Claude Code attaches), one more line in the terminal, Ctrl+G again, then Done & Submit.
 * The beats around a shortcut name its keys (shown as keycaps under the windows). Typing beats take CHAR_MS per
 * character; `{ auto }` text appears at once, like the composer's list continuation on Return.
 */
const CHAR_MS = 42;
const KEYS_MS = 1100;
const OPEN = ["Ctrl", "G"];
const DONE = ["⌘", "↩"];
const SUBMIT = ["⌘", "⇧", "↩"];
const PASTE = ["⌘", "V"];
// A pasted image is a PNG in PopGuy's cache: the composer shows it as a badge, the terminal gets its @path mention.
const BADGE = "[Pasted image #1]";
const MENTION = "@/Users/you/Library/Caches/dinh.thi.PopGuy/ComposerImages/6F1C2A9E.png";
const SCRIPT = [
  { wait: 700 },
  { typeTerm: "A long prompt is cramped here." },
  { shortcut: OPEN, wait: 450 },
  { shortcut: OPEN, keys: true },
  { shortcut: OPEN, open: true, wait: 700 },
  {
    typeComposer: [
      "\nIn PopGuy Composer, write freely:\n- many lines",
      "\n",
      { auto: "- " },
      "lists that continue",
      "\n",
      { auto: "- " },
      "screenshots: "
    ]
  },
  { shortcut: PASTE, wait: 350 },
  { shortcut: PASTE, keys: true, paste: BADGE },
  { shortcut: DONE, wait: 900 },
  { shortcut: DONE, keys: true, button: "done" },
  { shortcut: DONE, close: true, wait: 700 },
  { wait: 500 },
  { typeTerm: "\nBack in the terminal, still editable.", wait: 400 },
  { shortcut: OPEN, wait: 450 },
  { shortcut: OPEN, keys: true },
  { shortcut: OPEN, open: true, wait: 700 },
  { typeComposer: ["\nDone & Submit sends it all to Claude."] },
  { shortcut: SUBMIT, wait: 900 },
  { shortcut: SUBMIT, keys: true, button: "submit" },
  { shortcut: SUBMIT, close: true, submit: true, wait: 1200 },
  { wait: 2600 }
];

const typed = (parts) => parts.map((part) => (typeof part === "string" ? part : part.auto)).join("");
const typingMs = (parts) => parts.reduce((sum, part) => sum + (typeof part === "string" ? part.length * CHAR_MS : 0), 0);

function beatMs(beat) {
  if (beat.typeTerm) return beat.typeTerm.length * CHAR_MS + (beat.wait ?? 0);
  if (beat.typeComposer) return typingMs(beat.typeComposer);
  if (beat.keys) return KEYS_MS;
  return beat.wait ?? 0;
}

const LOOP_MS = SCRIPT.reduce((sum, beat) => sum + beatMs(beat), 0);

/** The first `ms` of typing `parts`: strings one character at a time, `{ auto }` text whole. */
function typedSoFar(parts, ms) {
  let out = "";
  let left = ms;
  for (const part of parts) {
    if (typeof part !== "string") {
      out += part.auto;
      continue;
    }
    const chars = Math.min(part.length, Math.floor(left / CHAR_MS));
    out += part.slice(0, chars);
    left -= chars * CHAR_MS;
    if (chars < part.length) break;
  }
  return out;
}

/** Everything on screen at `t` ms into the loop. */
function frameAt(t) {
  const frame = { shortcut: null, term: "", composer: "", open: false, submitted: false, keysDown: false, pressed: null };
  let start = 0;
  for (const beat of SCRIPT) {
    const ms = beatMs(beat);
    const into = t - start;
    if (into < 0) break;
    const whole = into >= ms;
    frame.shortcut = beat.shortcut ?? null;
    frame.keysDown = false;
    frame.pressed = null;
    if (beat.typeTerm) frame.term += whole ? beat.typeTerm : beat.typeTerm.slice(0, Math.floor(into / CHAR_MS));
    if (beat.typeComposer) frame.composer += whole ? typed(beat.typeComposer) : typedSoFar(beat.typeComposer, into);
    if (beat.paste && into > 250) frame.composer += beat.paste;
    if (beat.keys && into > 250 && into < 750) {
      frame.keysDown = true;
      frame.pressed = beat.button ?? null;
    }
    if (beat.open) {
      frame.open = true;
      frame.composer = frame.term.replace(MENTION, BADGE);
    }
    if (beat.close) {
      frame.open = false;
      const text = frame.composer.replace(BADGE, MENTION);
      frame.term = beat.submit ? "" : text;
      frame.submitted = Boolean(beat.submit);
      if (beat.submit) frame.sent = text;
    }
    start += ms;
  }
  return frame;
}

// The reduced-motion picture: the composer open over the terminal with the whole prompt in it, about to be Done.
const STILL_FRAME = frameAt(
  SCRIPT.slice(0, SCRIPT.findIndex((beat) => beat.button === "done")).reduce((sum, beat) => sum + beatMs(beat), 0)
);

/** The composer's simple Markdown: list markers in the secondary color (MarkdownHighlighter). */
function ComposerLine({ line }) {
  const marker = /^(\s*(?:[-*]|\d+\.) )(.*)$/.exec(line);
  if (!marker) return <>{line || "​"}</>;
  return (
    <>
      <span className="cdemo-composer__marker">{marker[1]}</span>
      {marker[2]}
    </>
  );
}

function PromptLines({ text, caret }) {
  const lines = text.split("\n");
  return lines.map((line, index) => (
    <p key={index} className="cdemo-term__line">
      <span className="cdemo-term__gutter">{index === 0 ? ">" : ""}</span>
      <span>
        {line}
        {caret && index === lines.length - 1 ? <span className="cdemo-caret cdemo-caret--block" /> : null}
      </span>
    </p>
  ));
}

/**
 * The Composer section's looping demo: Claude Code in a terminal and PopGuy's Composer window (drawn after
 * ComposerView: "PopGuy Composer" title, "Editing for Terminal", Cancel · Done · Done & Submit), and the shortcut
 * being pressed as keycaps under them. Decorative (screen readers skip it): the section's text says the same.
 */
export function ComposerDemo() {
  const stageRef = useRef(null);
  const inView = useInView(stageRef);
  const [reduced] = useState(prefersReducedMotion);
  const [t, setT] = useState(0);
  const running = inView && !reduced;

  useEffect(() => {
    if (!running) return undefined;
    const startedAt = performance.now() - t;
    const timer = setInterval(() => setT((performance.now() - startedAt) % LOOP_MS), 40);
    return () => clearInterval(timer);
    // `t` only seeds the resume point: restarting on every tick would reset the clock.
  }, [running]);

  const frame = reduced ? STILL_FRAME : frameAt(t);

  return (
    <div className="cdemo scene" ref={stageRef} aria-hidden="true">
      <div className="cdemo__inner">
        <div className={`cdemo-term ${frame.open ? "is-behind" : ""}`}>
          <div className="cdemo-term__bar">
            <span className="dots"><i /><i /><i /></span>
            <span className="cdemo-term__title">my-app — claude</span>
          </div>
          <div className="cdemo-term__body">
            <div className="cdemo-term__welcome">
              <p><span className="cdemo-term__star">✻</span> Welcome to Claude Code!</p>
              <p className="cdemo-term__dim">cwd: ~/my-app</p>
            </div>
            {frame.submitted ? (
              <>
                <div className="cdemo-term__sent"><PromptLines text={frame.sent} caret={false} /></div>
                <p className="cdemo-term__thinking">
                  <span className="cdemo-term__star cdemo-term__star--spin">✻</span> Thinking…
                </p>
              </>
            ) : null}
            <div className="cdemo-term__prompt">
              <PromptLines text={frame.term} caret={!frame.open} />
            </div>
            <p className="cdemo-term__dim cdemo-term__hint">? for shortcuts</p>
          </div>
        </div>

        <div className={`cdemo-composer ${frame.open ? "is-open" : ""}`}>
          <div className="mock-window__bar">
            <span className="dots"><i /><i /><i /></span>
            <span className="mock-window__title">PopGuy Composer</span>
          </div>
          <div className="cdemo-composer__editor">
            {frame.composer.split("\n").map((line, index, lines) => (
              <p key={index}>
                <ComposerLine line={line} />
                {index === lines.length - 1 ? <span className="cdemo-caret" /> : null}
              </p>
            ))}
          </div>
          {frame.composer.includes(BADGE) ? (
            <div className="cdemo-strip">
              {/* ComposerImageStrip: a 48 pt thumbnail tile with its badge name on a ribbon. */}
              <span className="cdemo-strip__tile">
                <span className="cdemo-strip__shot"><i /><i /><i /></span>
                <span className="cdemo-strip__ribbon"><span>Pasted image</span> #1</span>
              </span>
            </div>
          ) : null}
          <div className="cdemo-composer__foot">
            <span className="cdemo-composer__source">Editing for Terminal</span>
            <span className="mac-foot__spacer" />
            <span className="cdemo-btn">Cancel</span>
            <span className={`cdemo-btn cdemo-btn--primary ${frame.pressed === "done" ? "is-pressed" : ""}`}>Done</span>
            <span className={`cdemo-btn ${frame.pressed === "submit" ? "is-pressed" : ""}`}>Done &amp; Submit</span>
          </div>
        </div>

        <div className="cdemo-legend">
          {/* Keyed by shortcut, so each one fades in. */}
          {frame.shortcut ? (
            <p className="cdemo-legend__body" key={frame.shortcut.join("")}>
              {frame.shortcut.map((key, index) => (
                <kbd key={index} className={`cdemo-key ${frame.keysDown ? "is-down" : ""}`}>{key}</kbd>
              ))}
            </p>
          ) : null}
        </div>
      </div>
    </div>
  );
}
