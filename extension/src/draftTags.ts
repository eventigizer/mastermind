import * as vscode from 'vscode';

const SECTION = 'mastermind.draftTags';
const KEYS = ['pattern', 'colors'];
const REFRESH = 'markdown.preview.refresh';
const RULE = 'mastermind_draft_tags';
const TAG = 'mastermind_draft_tag';
const SHAPES = ['round', 'square'] as const;
const KEEP = 'keep';
const LIST_ITEM_OPEN = 'list_item_open';
const INLINE = 'inline';
const TEXT = 'text';
const SPAN = 'span';
const TAG_SEP = ',';
const ITEM_TO_WORDS = 2; // a list item's paragraph opens between the item and its first line
const COLOR = /^#(?:[0-9a-f]{3,4}|[0-9a-f]{6}|[0-9a-f]{8})$/i;

type Shape = (typeof SHAPES)[number];
interface TagColors {
  fill?: unknown;
  text?: unknown;
}

/** The slice of markdown-it this plugin touches — the preview hands its own instance in. */
interface Token {
  type: string;
  content: string;
  meta: unknown;
  children: Token[] | null;
}
interface State {
  tokens: Token[];
  Token: new (type: string, tag: string, nesting: number) => Token;
}
interface MarkdownIt {
  core: { ruler: { push(name: string, rule: (state: State) => void): void } };
  renderer: { rules: Record<string, (tokens: Token[], at: number) => string> };
  utils: { escapeHtml(text: string): string };
}

let pattern: RegExp | undefined;
let colors: Record<string, TagColors> = {};

function read(): void {
  const settings = vscode.workspace.getConfiguration(SECTION);
  const source = settings.get<unknown>('pattern', '');
  pattern = undefined;
  if (typeof source === 'string' && source !== '') {
    try {
      pattern = new RegExp(source, 'y');
    } catch (error) {
      void vscode.window.showWarningMessage(
        `Mastermind: ${SECTION}.pattern is not a regular expression, so no draft tags are drawn — ${(error as Error).message}`
      );
    }
  }
  const value = settings.get<unknown>('colors', {});
  colors = value !== null && typeof value === 'object' && !Array.isArray(value) ? (value as Record<string, TagColors>) : {};
}

function made(state: State, type: string, content: string, meta?: Shape): Token {
  const token = new state.Token(type, meta ? SPAN : '', 0);
  token.content = content;
  token.meta = meta;
  return token;
}

/** A list item's first line opening on the pattern: its `keep` group stays text, each tag in `round` and `square`
 * becomes a label of that shape, and the rest of the match goes — the file itself is never touched. */
function label(state: State): void {
  const line = pattern;
  if (line) {
    state.tokens.forEach((inline, at) => {
      const words = inline.type === INLINE && state.tokens[at - ITEM_TO_WORDS]?.type === LIST_ITEM_OPEN ? inline.children?.[0] : undefined;
      if (words?.type === TEXT) {
        line.lastIndex = 0;
        const head = line.exec(words.content);
        const groups = head?.groups;
        const tags = SHAPES.flatMap((shape) =>
          (groups?.[shape] ?? '')
            .split(TAG_SEP)
            .map((tag) => tag.trim())
            .filter((tag) => tag !== '')
            .map((tag) => made(state, TAG, tag, shape))
        );
        if (head && groups && tags.length > 0) {
          words.content = words.content.slice(head[0].length);
          inline.children?.unshift(...(groups[KEEP] ? [made(state, TEXT, groups[KEEP])] : []), ...tags);
        }
      }
    });
  }
}

const colorOf = (value: unknown): string | undefined => (typeof value === 'string' && COLOR.test(value) ? value : undefined);

/** The markdown preview's plugin hook: VS Code's markdown extension calls it with its markdown-it instance. A tag with
 * no colour, or a value that is no hex colour, is drawn outlined. */
export function extendMarkdownIt(md: MarkdownIt): MarkdownIt {
  md.core.ruler.push(RULE, label);
  md.renderer.rules[TAG] = (tokens, at) => {
    const tag = tokens[at].content;
    const set = Object.hasOwn(colors, tag) ? colors[tag] : undefined;
    const style = [`--mastermind-fill:${colorOf(set?.fill) ?? ''}`, `--mastermind-ink:${colorOf(set?.text) ?? ''}`]
      .filter((part) => !part.endsWith(':'))
      .join(';');
    return `<${SPAN} class="mastermind-tag mastermind-tag-${String(tokens[at].meta)}"${style ? ` style="${style}"` : ''}>${md.utils.escapeHtml(tag)}</${SPAN}>`;
  };
  return md;
}

/** Reads the settings now and on every change, then has open previews redraw — the preview caches a file's parse. */
export function wireDraftTags(context: vscode.ExtensionContext): void {
  read();
  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration((event) => {
      if (KEYS.some((key) => event.affectsConfiguration(`${SECTION}.${key}`))) {
        read();
        void vscode.commands.executeCommand(REFRESH);
      }
    })
  );
}
