using System.Text.Json;

namespace Mastermind;

/// <summary>
/// Sends a fixed prompt INTO a session by driving the Claude composer over CDP — the write-side sibling of
/// <see cref="CdpSwitcher"/> (which only navigates). We first switch the sidebar to the target session
/// (reusing the switch), then reach the same nested React frame, set the composer text and click send. The
/// composer is the stable <c>[aria-label="Message input"]</c> contenteditable; the send button is matched by
/// partial class (<c>button[class*=sendButton]</c>) since the hashed suffix changes per build. DOM-driven, so
/// it works on an UNFOCUSED window (no focus-steal — that's the whole point: reply to a waiting agent from the
/// panel). Submitting fires the session's UserPromptSubmit hook, so the card flips to WORKING on its own.
///
/// Every action re-confirms it is on the right sidebar by SESSION ID (<see cref="CdpJs.OnTarget"/>) before it
/// types or clicks — the guard that keeps a prompt or an ALLOW off the wrong session. Titles are not
/// identity; they only serve as the drift fallback documented in <see cref="CdpJs"/>. Best-effort: port off → no-op.
/// </summary>
internal static class CdpInjector
{
    public enum Result { PortOff, Sent, SwitchFailed, NoInput, DraftInWay, NotFound }

    private static List<CdpClient.Target> Webviews(List<CdpClient.Target> targets) => CdpSwitcher.Webviews(targets);

    /// <summary>The skeleton every session-addressed action shares: switch the target session's sidebar into view
    /// (<paramref name="cwd"/> narrows the probe to its project), then run <paramref name="js"/> in each webview until
    /// one answers <c>{match:true}</c> — the script's own <see cref="CdpJs.OnTarget"/> check, so only the target
    /// session's sidebar ever acts. <c>Hit</c> is that answer, or null when no sidebar matched.</summary>
    private static async Task<(CdpSwitcher.Result Switch, JsonElement? Hit)> RunOnSession(
        string sessionId, string sessionTitle, string cwd, string js)
    {
        var sw = await CdpSwitcher.TrySwitch(sessionId, sessionTitle, cwd: cwd);
        if (sw.Result is CdpSwitcher.Result.PortOff or CdpSwitcher.Result.NotFound) return (sw.Result, null);
        foreach (var wv in Webviews(await CdpClient.ListTargets()))
        {
            var v = await CdpClient.Eval(wv.Ws, js);
            if (v is JsonElement el && el.ValueKind == JsonValueKind.Object && Json.Flag(el,"match")) return (sw.Result, el);
        }
        return (sw.Result, null);
    }

    /// <param name="appendable">True (default) for PROSE prompts: a hand-typed draft already in the composer is
    /// KEPT — the prompt is appended after it (newline between) and the combined message sends, so you can write
    /// context by hand and finish with a canned command. False for SLASH COMMANDS (<c>/model …</c>): those only
    /// work as the WHOLE message — appended after a draft they'd arrive as plain prose and do nothing — so a
    /// non-empty composer returns <see cref="Result.DraftInWay"/> and nothing is touched. Never overwrites a
    /// draft either way (the old select-all + insertText silently destroyed unsent text).</param>
    public static async Task<Result> TrySend(string sessionId, string sessionTitle, string promptText, bool appendable = true, string cwd = null)
    {
        if ((string.IsNullOrWhiteSpace(sessionId) && string.IsNullOrWhiteSpace(sessionTitle))
            || string.IsNullOrWhiteSpace(promptText))
            return Result.NotFound;

        // The switch puts the target session's sidebar on screen; the inject JS re-confirms by session id, so we
        // type into the right session — not whatever each sidebar happened to be on.
        var (sw, hit) = await RunOnSession(sessionId, sessionTitle, cwd, SendJs(sessionId, sessionTitle, promptText, appendable));
        if (sw == CdpSwitcher.Result.PortOff) return Result.PortOff;
        if (sw == CdpSwitcher.Result.NotFound) return Result.SwitchFailed;
        if (hit is not JsonElement el) return Result.NotFound;
        if (Json.Flag(el,"sent")) return Result.Sent;
        if (Json.Flag(el,"draft")) return Result.DraftInWay;
        return Result.NoInput;   // found the target sidebar but no composer (selector drift)
    }

    /// <summary>Reach the Claude frame; bail unless it is on the target SESSION (so we only type into the
    /// session we mean). Focus the composer and insert via <c>insertText</c> (fires the editor's real input
    /// events): an empty composer just takes the text; a hand-typed draft is APPENDED to (caret to end,
    /// newline between) when <c>APPEND</c>, else refused as <c>{draft:true}</c>. Then click send (Enter
    /// keydown as a fallback).</summary>
    private static string SendJs(string sessionId, string title, string text, bool appendable)
    {
        var tx = JsonSerializer.Serialize(text);
        var ap = appendable ? "true" : "false";
        return "(()=>{" + CdpJs.Frame + CdpJs.SidOf + CdpJs.TitleHit + CdpJs.Compose + CdpJs.Target(sessionId, title)
             + CdpJs.OnTarget + @"
if(!onTarget)return{match:false};
const inp=d.querySelector('[aria-label=""Message input""]');
if(!inp)return{match:true,sent:false};
const APPEND=" + ap + @";
const cur=((inp.innerText||inp.textContent||'').trim());
if(cur&&!APPEND)return{match:true,sent:false,draft:true};
typeIn(inp," + tx + @");
return new Promise(res=>setTimeout(()=>{submit(inp);res({match:true,sent:true});},140));})()";
    }

    // ----- new-session dispatch ----------------------------------------------
    public enum CreateResult { PortOff, Sent, NotReached, NoComposer }

    /// <summary>Create a NEW conversation in the DEST project's sidebar and submit the command. Matches the dest
    /// sidebar by its current session's CWD (a new session has no id), opens a new session there — the old look's
    /// New-session button, else the new look's <c>New Session</c> view-title action (<see cref="CreateInNewLook"/>) —
    /// waits for the fresh composer, then injects+sends. Iterates webviews but ACTS on exactly one — the dest
    /// match. Best-effort: port off → PortOff; no attachable dest sidebar → NotReached (caller surfaces a retry).</summary>
    public static async Task<(CreateResult result, string sid)> TryCreateAndSend(string destKey, string commandText)
    {
        if (string.IsNullOrWhiteSpace(destKey) || string.IsNullOrWhiteSpace(commandText)) return (CreateResult.NotReached, null);
        var targets = await CdpClient.ListTargets();
        if (targets.Count == 0) return (CreateResult.PortOff, null);
        var webviews = Webviews(targets);
        if (webviews.Count == 0) return (CreateResult.NotReached, null);

        var js = CreateJs(destKey, commandText);
        foreach (var wv in webviews)
        {
            var v = await CdpClient.Eval(wv.Ws, js, timeoutMs: 8000);
            if (v is not JsonElement el || el.ValueKind != JsonValueKind.Object) continue;
            if (!Json.Flag(el,"match")) continue;   // not the dest sidebar
            var done = Json.Flag(el,"newLook") ? await CreateInNewLook(targets, wv, el, commandText) : el;
            if (done is JsonElement hit && Json.Flag(hit, "sent"))
            {
                // The JS polls the new session's id back out after send (may be null if it never landed in the cap).
                var sid = Json.Str(hit, "sid", null);
                return (CreateResult.Sent, sid);
            }
            return (CreateResult.NoComposer, null);   // matched dest, but the fresh composer never came up
        }
        return (CreateResult.NotReached, null);   // dest sidebar not attachable in any webview
    }

    /// <summary>A dest chat with no New-session button: its window page's <c>New Session</c> view-title action opens the
    /// new session in the chat, which then waits for it and sends as <see cref="CreateJs"/> does. Null where the page or
    /// the action is missing — the new look's anchor, or the old look's button drifted away.</summary>
    private static async Task<JsonElement?> CreateInNewLook(List<CdpClient.Target> targets, CdpClient.Target wv,
                                                            JsonElement probe, string text)
    {
        var page = CdpSwitcher.PageOf(targets, wv);
        var before = Json.Str(probe, "before", null);
        return page is not null && !string.IsNullOrEmpty(page.Ws) && await CdpSwitcher.ViewAction(page, "New Session")
            ? await CdpClient.Eval(wv.Ws, FreshSendJs(before, text), timeoutMs: 8000)
            : null;
    }

    private static string CreateJs(string destKey, string text)
    {
        var dk = JsonSerializer.Serialize(destKey);
        return "(()=>{" + CdpJs.Frame + CdpJs.SidOf + CdpJs.ActiveCwd + CdpJs.ByLabel + @"
const norm=s=>(s||'').replace(/\\/g,'/').replace(/\/+$/,'').toLowerCase();
const DK=" + dk + @";
// Match the dest window's sidebar by its CURRENT session's launch cwd. Prefix-match (== root OR under root),
// because a session launched from a subfolder reports that subfolder as its cwd while DK is the project root
// (finding H). A session-less sidebar yields '' which never matches — no click, no spray.
const c0=norm(activeCwd());
if(!(c0===DK||c0.startsWith(DK+'/')))return{match:false};
const before=activeSid();   // the dest session showing right now — the fresh session must differ from this
const nb=byLabel('New session');
if(!nb)return{match:true,newLook:true,before};   // the new look opens it from the window page (CreateInNewLook)
nb.click();
" + FreshSend(text) + "})()";
    }

    /// <summary>The dest chat after the new look's <c>New Session</c> press: <see cref="FreshSend"/> against the session
    /// it showed before the press.</summary>
    private static string FreshSendJs(string before, string text) =>
        "(()=>{" + CdpJs.Frame + CdpJs.SidOf + "const before=" + JsonSerializer.Serialize(before) + ";" + FreshSend(text) + "})()";

    /// <summary>The wait-and-send both looks share once a new session's press is made — needs <c>d</c>,
    /// <c>activeSid()</c> and <c>before</c>, the session the chat showed before the press.</summary>
    private static string FreshSend(string text)
    {
        var tx = JsonSerializer.Serialize(text);
        return CdpJs.Compose + @"
// Wait for the NEW session, not just an empty composer: an idle/finished OLD session already has an empty
// composer, so `empty` alone injects into the wrong conversation before createSession() swaps the DOM (finding
// B). Discriminator (verified live on 2.1.215): a new session shows activeSid()===null for a transient
// ~1.65s window, THEN self-assigns an id even with NO submit — so `===null` alone is timing-fragile. Accept
// EITHER null OR an id different from the pre-click `before`, so a slightly-late first poll still fires into the
// new session. Both fail-safe on the tab-open config (openNewInTab): there the sidebar keeps the OLD session, so
// activeSid() stays === before (never null, never changed) → the poll times out → sent:false (finding C).
return new Promise(res=>{let n=0;const iv=setInterval(()=>{
  n++;
  const inp=d.querySelector('[aria-label=""Message input""]');
  const cur=activeSid();
  const fresh=cur===null||(before!==null&&cur!==before);   // new empty session: null, or a different id than before
  const empty=inp&&!((inp.innerText||inp.textContent||'').trim());
  if(inp&&empty&&fresh){clearInterval(iv);
    typeIn(inp," + tx + @");
    setTimeout(()=>{submit(inp);
      // The new session self-assigns its id within ~1.65s of mounting; poll activeSid() until it lands so the
      // owner map records the REAL id (not the transient null). Bounded — resolve sent regardless after the cap.
      // `before` can read again here: recorded, it owns the file under a session that has ended, an ORPHAN row.
      let m=0;const iv2=setInterval(()=>{m++;const nsid=activeSid();
        if(nsid&&nsid!==before){clearInterval(iv2);res({match:true,sent:true,sid:nsid});}
        else if(m>16){clearInterval(iv2);res({match:true,sent:true,sid:null});}
      },120);},140);
    return;}
  if(n>30){clearInterval(iv);res({match:true,sent:false});}   // ~4.5s cap → NoComposer (dest matched, new session never mounted)
},150);});";
    }

    // ----- #5 per-prompt allow / deny ----------------------------------------
    public enum PermissionResult { PortOff, Answered, SwitchFailed, NoDialog }

    /// <summary>
    /// Answer a single pending permission from the card — <paramref name="allow"/> clicks the FIRST action
    /// button (allow-once), else the LAST (deny). The dialog's option COUNT varies (2/3/4) so we pick by
    /// POSITION, never an absolute number; the middle buttons are the broader "allow for all" grants we
    /// deliberately skip (allow-once is the point — auto-allow is the blanket path). Switch to the session's
    /// sidebar first. Caller handles the SwitchFailed case (a backgrounded permission isn't in CDP until its
    /// window is raised — see the draft constraint).
    /// </summary>
    public static async Task<PermissionResult> TryAnswerPermission(string sessionId, string sessionTitle, bool allow, string cwd = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) && string.IsNullOrWhiteSpace(sessionTitle))
            return PermissionResult.NoDialog;

        var (sw, hit) = await RunOnSession(sessionId, sessionTitle, cwd, PermissionJs(sessionId, sessionTitle, allow));
        if (sw == CdpSwitcher.Result.PortOff) return PermissionResult.PortOff;
        if (sw == CdpSwitcher.Result.NotFound) return PermissionResult.SwitchFailed;
        // No matching sidebar, or matched but no pending dialog → NoDialog either way.
        return hit is JsonElement el && Json.Flag(el,"clicked") ? PermissionResult.Answered : PermissionResult.NoDialog;
    }

    private static string PermissionJs(string sessionId, string title, bool allow)
    {
        var pick = allow ? "btns[0]" : "btns[btns.length-1]";   // first = allow-once, last = deny
        return "(()=>{" + CdpJs.Frame + CdpJs.SidOf + CdpJs.TitleHit + CdpJs.Target(sessionId, title)
             + CdpJs.OnTarget + CdpJs.DialogButtons + CdpJs.Arm + @"
if(!onTarget)return{match:false};
const btns=dialogButtons();
if(!btns.length)return{match:true,clicked:false};
const t=" + pick + @";
return press(t).then(on=>on?{match:true,clicked:true,label:((t.innerText||'').trim().slice(0,40))}
:{match:true,clicked:false,disabled:true});})()";
    }

    // ----- archive a session -------------------------------------------------
    public enum ArchiveResult { PortOff, Archived, NotFound, NoButton, SwitchFailed, ReopenFailed }

    /// <summary>The archive outcome plus the session the sidebar was moved onto first (null when it was showing
    /// another session already, or the project had no other live session to move to).</summary>
    public readonly record struct ArchiveOutcome(ArchiveResult Result, string SwitchedTo);

    /// <summary>
    /// Archive a session through the extension's OWN row button — the session list's <c>title="Archive session"</c>
    /// icon — so the extension does its own bookkeeping: the archived set written through its memento and that
    /// window's other lists refreshed. It exposes no command or URI for it. Identity is the session id only; there
    /// is no title fallback, since a name match could put the wrong session away. The old look's list is the
    /// sidebar's dropdown (<see cref="ArchiveJs"/>), the new look's the chat's own history (<see cref="ArchiveInHistory"/>).
    ///
    /// Archiving the session a sidebar is SHOWING makes the extension open a blank new session there. So when the
    /// target is the active one, the script first switches that sidebar to the first of <paramref name="neighbours"/>
    /// it lists, then archives; with no neighbour listed it archives anyway and the extension opens its blank
    /// session. A sidebar showing the target is tried first, because that is the one the extension would blank.
    /// </summary>
    public static async Task<ArchiveOutcome> TryArchive(string sessionId, string cwd, IReadOnlyList<string> neighbours)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return new(ArchiveResult.NotFound, null);
        var targets = await CdpClient.ListTargets();
        if (targets.Count == 0) return new(ArchiveResult.PortOff, null);
        var webviews = Webviews(targets);
        if (webviews.Count == 0) return new(ArchiveResult.NotFound, null);

        var sidebars = await CdpSwitcher.ProbeSidebars(webviews);
        var shortlist = CdpSwitcher.Shortlist(sidebars, webviews, cwd).OrderBy(p => p.Sid == sessionId ? 0 : 1).ToList();
        var nbs = neighbours ?? Array.Empty<string>();
        var js = ArchiveJs(sessionId, nbs);
        var newLook = new List<CdpSwitcher.Probe>();
        foreach (var cand in shortlist)
        {
            var v = await CdpClient.Eval(cand.Wv.Ws, js, timeoutMs: 9000);
            if (v is not JsonElement el || el.ValueKind != JsonValueKind.Object) continue;
            if (Json.Flag(el,"newLook")) { newLook.Add(cand); continue; }
            if (!Json.Flag(el,"match")) continue;
            return Outcome(el, null);
        }
        foreach (var chat in newLook)
        {
            if (await ArchiveInHistory(targets, chat, sessionId, nbs) is { } done) return done;
        }
        return new(ArchiveResult.NotFound, null);
    }

    /// <summary>A matched archive script's answer as an outcome — <paramref name="switchedTo"/> stands in when the answer
    /// names no move of its own.</summary>
    private static ArchiveOutcome Outcome(JsonElement el, string switchedTo)
    {
        var to = Json.Str(el, "switchedTo", switchedTo);
        var result = Json.Flag(el,"archived") ? ArchiveResult.Archived
                   : Json.Flag(el,"switchFailed") ? ArchiveResult.SwitchFailed
                   : Json.Flag(el,"reopenFailed") ? ArchiveResult.ReopenFailed
                   : ArchiveResult.NoButton;
        return new(result, result == ArchiveResult.SwitchFailed ? null : to);
    }

    /// <summary>The new look's archive in one chat: its own history opened and hidden from its window page
    /// (<see cref="CdpSwitcher.History"/>), and <see cref="HistoryArchiveJs"/> run twice when the chat shows the
    /// target — once to move it onto a neighbour, whose row press closes the history, then, the history reopened, to
    /// archive; a reopen that lists no target answers <c>ReopenFailed</c>. Null when this chat's history does not list
    /// the session.</summary>
    private static async Task<ArchiveOutcome?> ArchiveInHistory(List<CdpClient.Target> targets, CdpSwitcher.Probe chat,
                                                                string sessionId, IReadOnlyList<string> neighbours)
    {
        ArchiveOutcome? outcome = null;
        var page = CdpSwitcher.PageOf(targets, chat.Wv);
        if (page is not null && !string.IsNullOrEmpty(page.Ws) && await CdpSwitcher.History(page, open: true))
        {
            var v = await CdpClient.Eval(chat.Wv.Ws, HistoryArchiveJs(sessionId, neighbours, move: true), timeoutMs: 9000);
            if (v is JsonElement el && el.ValueKind == JsonValueKind.Object && Json.Flag(el,"match"))
            {
                var movedTo = Json.Str(el, "movedTo", null);
                outcome = Outcome(el, null);
                if (movedTo != null)
                {
                    outcome = new(ArchiveResult.ReopenFailed, movedTo);
                    if (await CdpSwitcher.History(page, open: true)
                        && await CdpClient.Eval(chat.Wv.Ws, HistoryArchiveJs(sessionId, neighbours, move: false), timeoutMs: 9000)
                           is JsonElement again && again.ValueKind == JsonValueKind.Object && Json.Flag(again, "match"))
                        outcome = Outcome(again, movedTo);
                }
            }
            await CdpSwitcher.History(page, open: false);
        }
        return outcome;
    }

    /// <summary>In a new-look chat whose history is opening: the target row by its own fiber id, waited for briefly. With
    /// <paramref name="move"/> and the chat showing the target, a press on the first listed neighbour's row moves the
    /// chat onto it (<c>movedTo</c>); otherwise a hover over the target row renders its archive span, still
    /// <c>visibility:hidden</c>, which a full press then answers.</summary>
    private static string HistoryArchiveJs(string sessionId, IReadOnlyList<string> neighbours, bool move) =>
        "(()=>{" + CdpJs.Frame + CdpJs.Chat + CdpJs.SidOf + CdpJs.RowOf + CdpJs.Arm + @"
const SID=" + JsonSerializer.Serialize(sessionId) + @";
const NB=" + JsonSerializer.Serialize(neighbours) + @";
const MOVE=" + (move ? "true" : "false") + @";
const wait=ms=>new Promise(r=>setTimeout(r,ms));
return (async()=>{const row=await rowSoon(SID);
if(!row)return{claude:true,match:false};
const nb=MOVE&&activeSid()===SID?NB.find(id=>rowOf(id)):null;
if(nb){
  let n=0;
  if(await press(rowOf(nb)))while(activeSid()!==nb&&n<30){await wait(100);n++;}
  return activeSid()===nb?{claude:true,match:true,movedTo:nb}:{claude:true,match:true,switchFailed:true};
}
await arm(row);await wait(300);
const btn=row.querySelector('[title=""Archive session""]');
const archived=btn?await press(btn):false;
if(archived)await wait(300);
return{claude:true,match:true,archived};
})();})()";

    /// <summary>The old look: open Session history, find the target row by session id, move the sidebar off it when it
    /// is the active session, click the row's archive icon, close the dropdown. The icon is hover-revealed CSS
    /// (<c>visibility:hidden</c>), which a scripted <c>click()</c> ignores. A Claude chat with no dropdown answers
    /// <c>newLook</c>.</summary>
    private static string ArchiveJs(string sessionId, IReadOnlyList<string> neighbours)
    {
        return "(()=>{" + CdpJs.Frame + CdpJs.Chat + CdpJs.SidOf + CdpJs.RowOf + CdpJs.ByLabel + @"
const SID=" + JsonSerializer.Serialize(sessionId) + @";
const NB=" + JsonSerializer.Serialize(neighbours) + @";
const hb=byLabel('Session history');
if(!hb)return{claude:true,newLook:true};
const wait=ms=>new Promise(r=>setTimeout(r,ms));
const open=async()=>{if(!rows().length){hb.click();await wait(250);}};
const close=()=>{if(rows().length)hb.click();};
return (async()=>{
await open();
let row=rowOf(SID);
if(!row){close();return{claude:true,match:false};}
let switchedTo=null;
if(activeSid()===SID){
  const nb=NB.find(id=>rowOf(id));
  if(nb){
    rowOf(nb).click();
    let n=0;while(activeSid()!==nb&&n<30){await wait(100);n++;}
    if(activeSid()!==nb){close();return{claude:true,match:true,switchFailed:true};}
    switchedTo=nb;
    await open();
    row=rowOf(SID);
    if(!row){close();return{claude:true,match:true,reopenFailed:true,switchedTo};}
  }
}
const btn=row.querySelector('[title=""Archive session""]');
if(!btn){close();return{claude:true,match:true,archived:false,switchedTo};}
btn.click();
await wait(300);
close();
return{claude:true,match:true,archived:true,switchedTo};
})();})()";
    }
}
