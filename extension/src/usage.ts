import * as vscode from 'vscode';
import { esc } from './badge';
import { Client, Message } from './client';

type Limit = { kind: string; percent: number; severity: string; resetsAt: string; model: string };

/** Bright enough to catch the eye on any status-bar colour; the warning background is the badge's permission signal. */
const WARNING_TEXT = '#FFD84D';

/** A row's name, classified on the server's kind — the 5-hour window is its `session` meter. */
export function limitName(l: Limit): string {
  const scope = l.model ? `, ${l.model}` : '';
  if (l.kind === 'session') return `5-hour window${scope}`;
  if (l.kind === 'weekly_all') return 'Weekly, all models';
  if (l.kind.startsWith('weekly')) return `Weekly${scope}`;
  return `${l.kind.replace(/_/g, ' ')}${scope}`;
}

function resets(iso: string): string {
  const at = new Date(iso);
  return Number.isNaN(at.getTime())
    ? ''
    : ` · resets ${at.toLocaleString(undefined, { weekday: 'short', hour: '2-digit', minute: '2-digit' })}`;
}

/**
 * The plan's usage beside the badge: the active row closest to its limit — a clock for the 5-hour window, a calendar
 * for a weekly one — and every active row with its reset on hover. Coloured by the server's own grading of that row,
 * never graded here: yellow text on `warning`, the error background on `critical`. Hidden while Mastermind is off, on
 * a plan that reports no limits, and before the first reading.
 */
export class Usage implements vscode.Disposable {
  private readonly item = vscode.window.createStatusBarItem('mastermind.usage', vscode.StatusBarAlignment.Right, 99.5);
  private reading: Message | undefined;
  private open = false;

  constructor(client: Client) {
    this.item.name = 'Mastermind: Plan usage';
    client.on('usage', (m: Message) => {
      this.reading = m;
      this.render();
    });
    client.onState((open) => {
      this.open = open;
      if (!open) this.reading = undefined;
      this.render();
    });
    this.render();
  }

  private render(): void {
    const rows = this.open && this.reading?.available === true && Array.isArray(this.reading.limits) ? (this.reading.limits as Limit[]) : [];
    const top = rows.reduce<Limit | undefined>((most, l) => (most === undefined || l.percent > most.percent ? l : most), undefined);
    if (top === undefined) this.item.hide();
    else {
      this.item.text = `${top.kind.startsWith('weekly') ? '$(calendar)' : '$(clock)'} ${top.percent}%`;
      this.item.color = top.severity === 'warning' ? WARNING_TEXT : undefined;
      this.item.backgroundColor = top.severity === 'critical' ? new vscode.ThemeColor('statusBarItem.errorBackground') : undefined;
      const tip = new vscode.MarkdownString('**Plan usage**\n\n');
      rows.forEach((l) => tip.appendMarkdown(`- ${esc(limitName(l))}: ${l.percent}%${esc(resets(l.resetsAt))}\n`));
      tip.appendMarkdown(`\nRead at ${esc(this.reading?.readAt)}`);
      this.item.tooltip = tip;
      this.item.show();
    }
  }

  dispose(): void {
    this.item.dispose();
  }
}
