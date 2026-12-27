# Changelog

## 1.0.6

- Your plan's usage stays beside the badge. It used to vanish for up to five minutes at a time and come back,
  mostly while sessions were busy, because Claude Code sometimes answers without the list of limits; Mastermind now
  keeps the last reading until the next full answer.
- The activity log's usage lines say when the reading was made, and note each answer that came without its limits.
- The Claude health check explains antivirus load that comes from program starts, which a folder exclusion never eases.

## 1.0.5

- Draft tags: the tags a list item opens with — `(bug)`, `[ask]`, or any shape you describe — show as coloured labels
  in the markdown preview, each in the colours you set, while the file stays plain text. Set the line's shape in
  Draft Tags: Pattern and each tag's colours in Draft Tags: Colors; both are empty by default, which draws nothing.

## 1.0.4

- Your plan's usage sits beside the badge: the limit closest to full — a clock for the 5-hour window, a calendar for a
  weekly one — with every limit and its reset time on hover. It turns yellow, then red, as Claude Code's own panel
  grades it.
- A card's context bar fills against the model's real window where Mastermind's hooks are set up, so a session on a
  smaller window no longer reads emptier than it is.

## 1.0.3

- A dragged card keeps its place right after the card it was dropped after, and every other card keeps the default
  order — new and renamed sessions still land where they belong. Card orders saved by an earlier version reset once.
- A card moves only when it is dragged somewhere new: a click that wobbles stays a click, and a drop back on its own
  place changes nothing.

## 1.0.2

- Works in Claude Code's new panel look as well as the old one, each window by the look it runs: switching to a
  session, sending a prompt, allow and deny, archive, the model toggle and a new-agent dispatch.
- The startup check of the panel's selectors covers each look, and runs again as each window connects.
- Archiving a card lets Claude Code end the session's process itself first, and the reaper spares an archived session
  still running background work.
- Transcripts, the session registry and IDE locks are read with sharing, so Claude Code's own writes never fail
  mid-read.

## 1.0.1

- Size every card from the handle in its lower-right corner; double-click it for the default size. Fullscreen keeps
  two cards per column.
- Drag a card to a new place in the list. The order survives a restart, and the tray's "Reset card order" puts it back.
- Right-click a card to give it a glow colour.
- A new-agent dispatch opens the receiving window's Claude side bar when it is closed, then sends.

## 1.0.0

The first public release.
