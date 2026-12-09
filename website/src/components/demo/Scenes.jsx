import {
  ArrowRight,
  ArrowUp,
  Copy,
  MessagesSquare,
  Move,
  Pencil,
  Pin,
  RotateCw,
  Undo2,
  X,
  Braces,
  Link2,
  MessageSquareText,
  Play,
  Plus,
  Quote,
  ScanText,
  Search,
  Smile,
  Sparkles,
  SquareTerminal,
  Workflow
} from "lucide-react";
import { TOOLBAR_ACTIONS, Toolbar } from "./Toolbar";

const SHORT_TOOLBAR = TOOLBAR_ACTIONS.filter(({ key }) => ["improve", "translate", "speak"].includes(key));

// Small looping drawings for the feature cards. Every one is decorative (aria-hidden): the card text says it all.
// Their CSS loops run only while on screen (.scene.is-playing, see useScrollEffects).

export function ImproveScene() {
  return (
    <div className="scene scene-improve mac-card" aria-hidden="true">
      <span className="mac-segmented">
        <span className="is-on">Diff</span>
        <span>Text</span>
      </span>
      <p className="scene-improve__text">
        <span className="d-del">Their</span><span className="d-add">They're</span> going to love the new{" "}
        <span className="d-del">desing</span><span className="d-add">design</span>, it feels{" "}
        <span className="d-del">more faster</span><span className="d-add">faster</span> everywhere.
      </p>
      <div className="mac-foot">
        <span className="mac-btn mac-btn--icon"><Copy aria-hidden="true" /></span>
        <span className="mac-btn mac-btn--primary"><Undo2 aria-hidden="true" />Paste back</span>
        <span className="mac-btn mac-btn--icon"><RotateCw aria-hidden="true" /></span>
        <span className="mac-foot__spacer" />
        <span className="mac-btn"><X aria-hidden="true" />Cancel</span>
      </div>
    </div>
  );
}

const translations = [
  ["FR", "Les bons outils savent se faire oublier."],
  ["JA", "良い道具は、邪魔をしない。"],
  ["VI", "Công cụ tốt không làm phiền bạn."],
  ["ES", "Las buenas herramientas no estorban."],
  ["DE", "Gute Werkzeuge stehen nicht im Weg."]
];

export function TranslateScene() {
  return (
    <div className="scene scene-translate" aria-hidden="true">
      <p className="scene-translate__src"><span className="tag">EN</span>Good tools stay out of the way.</p>
      <div className="scene-translate__ticker">
        <ul>
          {[...translations, translations[0]].map(([lang, text], index) => (
            <li key={index}><span className="tag tag--accent">{lang}</span>{text}</li>
          ))}
        </ul>
      </div>
      <p className="scene-translate__by">DeepL · Google Translate · any AI model</p>
    </div>
  );
}

const FOLLOW_UP_SELECTION = "thanks so much for all you patience";
const FOLLOW_UP_RESULT = "Thanks so much for all of your patience.";
const FOLLOW_UP_ASK = "Make it shorter";
// The Follow-up window's default action buttons: the first three toolbar actions that can run on a result.
const FOLLOW_UP_ACTIONS = TOOLBAR_ACTIONS.filter(({ key }) => ["improve", "shorten", "proofread"].includes(key));

function SelectedText({ text }) {
  return (
    <p className="scene-panel__selection">
      <Quote aria-hidden="true" />
      {text}
    </p>
  );
}

function DiffTextRow({ diff }) {
  return (
    <div className="mac-foot">
      <span className="mac-segmented">
        <span className={diff ? "is-on" : ""}>Diff</span>
        <span className={diff ? "" : "is-on"}>Text</span>
      </span>
      <span className="mac-foot__spacer" />
      <span className="mac-btn mac-btn--icon"><Copy aria-hidden="true" /></span>
    </div>
  );
}

function ClickPointer() {
  return (
    <svg className="click-pointer" viewBox="0 0 24 24" width="20" height="20">
      <path d="M5 3.2v16.1l4.3-4.1 2.7 6.1 3-1.3-2.7-6h6z" />
    </svg>
  );
}

/**
 * The toolbar's result panel (ToolbarView) with the selected text on top. `click` names the button the pointer
 * clicks: "followUp" or "pin". A diff result (Improve) has the Diff/Text switch; any other result can be edited.
 */
function ResultPanel({ selection, result, diff, click }) {
  return (
    <div className="scene-panel__result mac-card">
      <SelectedText text={selection} />
      {diff ? (
        <span className="mac-segmented">
          <span>Diff</span>
          <span className="is-on">Text</span>
        </span>
      ) : null}
      <p className="scene-panel__text">{result}</p>
      <div className="mac-foot">
        <span className="mac-btn mac-btn--icon"><Copy aria-hidden="true" /></span>
        <span className="mac-btn mac-btn--primary"><Undo2 aria-hidden="true" />Paste back</span>
        {diff ? null : <span className="mac-btn mac-btn--icon"><Pencil aria-hidden="true" /></span>}
        <span className="mac-btn mac-btn--icon"><RotateCw aria-hidden="true" /></span>
        <span className={`mac-btn mac-btn--primary ${click === "followUp" ? "click-target" : ""}`}>
          <MessagesSquare aria-hidden="true" />Follow-up
          {click === "followUp" ? <ClickPointer /> : null}
        </span>
        <span className={`mac-btn mac-btn--icon ${click === "pin" ? "click-target" : ""}`}>
          <Pin aria-hidden="true" />
          {click === "pin" ? <ClickPointer /> : null}
        </span>
        <span className="mac-btn mac-btn--icon"><X aria-hidden="true" /></span>
      </div>
    </div>
  );
}

/** The Follow-up window's bar: the drag handle, then Pin (filled while pinned) and Close. */
function WindowBar({ pinned = false }) {
  return (
    <div className="scene-panel__bar">
      <Move className="scene-panel__move" aria-hidden="true" />
      <span className="mac-foot__spacer" />
      <span className="mac-btn mac-btn--icon"><Pin aria-hidden="true" fill={pinned ? "currentColor" : "none"} /></span>
      <span className="mac-btn mac-btn--icon"><X aria-hidden="true" /></span>
    </div>
  );
}

// Follow-up, after the app (FollowUpView): an Improve result in the toolbar's panel, the pointer clicks its
// Follow-up button, and the result moves to the Follow-up window: the selected text and the result. Then an
// instruction is typed and sent, and shows in the window with its new answer. Its resting frame (reduced motion) is the window with the whole conversation.
export function FollowUpScene() {
  return (
    <div className="scene scene-panel scene-followup" aria-hidden="true">
      <ResultPanel selection={FOLLOW_UP_SELECTION} result={FOLLOW_UP_RESULT} diff click="followUp" />

      <div className="scene-followup__window scene-panel__window mac-card">
        <div className="scene-panel__head">
          <WindowBar />
          <SelectedText text={FOLLOW_UP_SELECTION} />
        </div>
        <div className="scene-followup__messages">
          <div className="scene-panel__message">
            <DiffTextRow diff={false} />
            <p className="scene-panel__text">{FOLLOW_UP_RESULT}</p>
          </div>
          <p className="scene-followup__ask">{FOLLOW_UP_ASK}</p>
          <div className="scene-panel__message scene-followup__answer">
            <DiffTextRow diff />
            <p className="scene-panel__text">
              Thanks <span className="mdiff-del">so much</span> for <span className="mdiff-del">all of</span> your
              patience.
            </p>
          </div>
        </div>
        <div className="scene-followup__bottom">
          <div className="mac-foot">
            {FOLLOW_UP_ACTIONS.map(({ key, Icon }) => (
              <span key={key} className="mac-btn mac-btn--icon"><Icon aria-hidden="true" /></span>
            ))}
          </div>
          <div className="scene-followup__input">
            <span className="scene-followup__field">
              <span className="scene-followup__placeholder">Ask for a change (e.g. more formal)</span>
              <span className="scene-followup__typed">
                {[...FOLLOW_UP_ASK].map((char, index) => (
                  <span key={index} style={{ "--i": index }}>{char}</span>
                ))}
              </span>
            </span>
            <span className="mac-btn mac-btn--icon mac-btn--primary scene-followup__send">
              <ArrowUp aria-hidden="true" />
            </span>
          </div>
        </div>
        <div className="mac-foot">
          <span className="mac-btn mac-btn--icon"><Copy aria-hidden="true" /></span>
          <span className="mac-btn mac-btn--primary"><Undo2 aria-hidden="true" />Put back</span>
        </div>
      </div>
    </div>
  );
}

const pinned = [
  ["Good tools stay out of the way.", "Les bons outils savent se faire oublier."],
  [FOLLOW_UP_SELECTION, FOLLOW_UP_RESULT],
  ["we were planning to ship tomorrow but the build broke", "Shipping moves to Friday: the build broke."]
];

// Pin, after the app: the pointer clicks Pin on a Translate result, which stays on screen as a pinned window
// (filled pin, Follow-up beside Copy, no Put back), then more pinned results open, each slightly offset from the
// last. Its resting frame (reduced motion) is the three pinned windows.
export function PinScene() {
  return (
    <div className="scene scene-panel scene-pin" aria-hidden="true">
      <ResultPanel selection={pinned[0][0]} result={pinned[0][1]} click="pin" />
      {pinned.map(([selection, result], index) => (
        <div key={index} className="scene-pin__window scene-panel__window mac-card" style={{ "--i": index }}>
          <div className="scene-panel__head">
            <WindowBar pinned />
            <SelectedText text={selection} />
          </div>
          <div className="scene-panel__message">
            <p className="scene-panel__text">{result}</p>
          </div>
          <div className="mac-foot">
            <span className="mac-btn mac-btn--icon"><Copy aria-hidden="true" /></span>
            <span className="mac-btn mac-btn--primary"><MessagesSquare aria-hidden="true" />Follow-up</span>
          </div>
        </div>
      ))}
    </div>
  );
}

const custom = [
  { key: "summarize", label: "Summarize", Icon: MessageSquareText },
  { key: "search", label: "Search", Icon: Search },
  { key: "emojify", label: "Emojify", Icon: Smile },
  { key: "base64", label: "Base64", Icon: Braces }
];

export function CustomScene() {
  return (
    <div className="scene scene-custom" aria-hidden="true">
      <div className="scene-custom__bar">
        <span className="tb__logo"><img src="/mascot.png" alt="" /></span>
        {custom.map(({ key, label, Icon }, index) => (
          <span key={key} className="pop-chip" style={{ "--i": index }}>
            <Icon aria-hidden="true" />{label}
          </span>
        ))}
        <span className="pop-chip pop-chip--add"><Plus aria-hidden="true" /></span>
      </div>
      <div className="scene-custom__types">
        <span><Sparkles aria-hidden="true" />Prompt</span>
        <span><Link2 aria-hidden="true" />URL</span>
        <span><SquareTerminal aria-hidden="true" />Shell</span>
        <span><Braces aria-hidden="true" />AppleScript</span>
        <span><Workflow aria-hidden="true" />Shortcut</span>
      </div>
    </div>
  );
}

export function HotkeyScene() {
  return (
    <div className="scene scene-hotkey" aria-hidden="true">
      <div className="keys">
        <kbd className="key key--wide">⌘</kbd>
        <kbd className="key key--c1">C</kbd>
        <kbd className="key key--c2">C</kbd>
      </div>
      <div className="scene-hotkey__result">
        <ArrowRight aria-hidden="true" />
        <span className="pop-chip"><Sparkles aria-hidden="true" />Improve</span>
      </div>
    </div>
  );
}

export function SpeakScene() {
  return (
    <div className="scene scene-speak" aria-hidden="true">
      <span className="play"><Play aria-hidden="true" /></span>
      <div className="wave">
        {Array.from({ length: 28 }, (_, index) => (
          <i key={index} style={{ "--i": index, "--h": 0.25 + ((index * 37) % 11) / 14 }} />
        ))}
      </div>
    </div>
  );
}

export function LookupScene() {
  return (
    <div className="scene scene-lookup" aria-hidden="true">
      <p className="scene-lookup__word">serendipity</p>
      <p className="scene-lookup__ipa">/ˌsɛr.ənˈdɪp.ɪ.ti/ · noun</p>
      <p className="scene-lookup__def">Finding something good without looking for it.</p>
    </div>
  );
}

export function OcrScene() {
  return (
    <div className="scene scene-ocr" aria-hidden="true">
      <div className="scene-ocr__shot">
        <div className="fake-img" />
        <div className="fake-lines"><i /><i /><i /></div>
        <div className="ocr-frame"><span className="ocr-scan" /></div>
      </div>
      <span className="pop-chip scene-ocr__chip"><ScanText aria-hidden="true" />3 lines captured</span>
    </div>
  );
}

const emoji = ["🎉", "🥳", "🎊", "✨", "🙌", "🚀", "💡", "🔥", "👏", "😄"];

export function EmojiScene() {
  return (
    <div className="scene scene-emoji" aria-hidden="true">
      <div className="emoji-search"><kbd className="key key--sm">⌘</kbd><kbd className="key key--sm">;</kbd><span>party</span></div>
      <div className="emoji-grid">
        {emoji.map((char) => <span key={char}>{char}</span>)}
        <i className="emoji-ring" />
      </div>
    </div>
  );
}

const recent = [
  ["Improve", "We were planning to ship tomorrow…"],
  ["Translate", "Les bons outils savent se faire…"],
  ["Summarize", "Three takeaways from the call…"],
  ["Proofread", "Thanks for your patience, team."]
];
// The first three again at the end, so the ticker's last frame matches its first.
const history = [...recent, ...recent.slice(0, 3)];

export function HistoryScene() {
  return (
    <div className="scene scene-history" aria-hidden="true">
      <ul>
        {history.map(([action, text], index) => (
          <li key={index}><span className="tag tag--accent">{action}</span><span>{text}</span></li>
        ))}
      </ul>
    </div>
  );
}

export function PlatformScene() {
  return (
    <div className="scene scene-platform" aria-hidden="true">
      <div className="os-card">
        <span className="os-card__dots"><i /><i /><i /></span>
        <Toolbar actions={SHORT_TOOLBAR} />
        <span className="os-card__label">macOS 13+</span>
      </div>
      <div className="os-card os-card--win">
        <span className="os-card__winbar"><i /><i /><i /></span>
        <Toolbar actions={SHORT_TOOLBAR} />
        <span className="os-card__label">Windows 11</span>
      </div>
    </div>
  );
}
