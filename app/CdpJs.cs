using System.Text.Json;

namespace Mastermind;

/// <summary>
/// The shared JS fragments every CDP action injects — one definition of "which session is this, really".
///
/// A session is identified by its REAL session id (the one in <c>~/.claude/sessions/&lt;pid&gt;.json</c> and the
/// <c>.jsonl</c> filename), read out of the Claude sidebar's React internals: walk UP the fiber chain from a DOM
/// element to <c>memoizedProps.session.sessionId.v</c>. Titles are NOT identity — the agent regenerates its
/// ai-title mid-session, so a cached title goes stale between the card's meta sweep and your click, and two
/// sessions can legitimately share one. Ids never change and never collide.
///
/// Beware the neighbour: <c>session.internalId</c> is a DIFFERENT UUID sitting right next to
/// <c>session.sessionId</c>. Only the latter is the id Mastermind's cards, registry and transcripts key on.
///
/// TITLE FALLBACK — deliberately narrow. The fiber path is an extension internal a Claude update can move
/// without warning; when it does, id matching returns nothing and every CDP action would silently no-op. So we
/// fall back to matching by title, but ONLY when the id path yielded nothing at all (genuine drift) — never as
/// a "couldn't find that id, guess by name" path, which would let an action land on the wrong session. Callers
/// surface the fallback loudly in the activity log; <see cref="SelectorSelfCheck"/> checks the anchor at startup and after each window connects.
/// </summary>
internal static class CdpJs
{
    /// <summary>Defines <c>sidOf(el)</c> (fiber walk → session id) and <c>activeSid()</c> (the session this
    /// sidebar is currently showing). The active anchors are the composer / send / menu button — measured;
    /// <c>titleText</c>'s ancestors carry no session prop, so it is NOT usable here.</summary>
    public const string SidOf = @"
const sidOf=(el)=>{if(!el)return null;
const k=Object.keys(el).find(x=>x.startsWith('__reactFiber$'));
let f=k?el[k]:null;
for(let i=0;f&&i<12;i++,f=f.return){const p=f.memoizedProps;
if(p&&p.session&&p.session.sessionId){const s=p.session.sessionId;
const v=(s&&typeof s==='object'&&'v' in s)?s.v:s;
if(typeof v==='string'&&v)return v;}}
return null;};
const activeSid=()=>sidOf(d.querySelector('[aria-label=""Message input""]'))
||sidOf(d.querySelector('button[class*=sendButton]'))
||sidOf(d.querySelector('button[class*=menuButton]'));
";

    /// <summary>Defines <c>activeCwd()</c> — the launch cwd of the session this sidebar currently shows, read off
    /// the same fiber as the id (memoizedProps.session.cwd). Like <c>sessionId</c>, <c>cwd</c> is a BOXED signal
    /// (<c>{v: "c:\…"}</c>, verified live 2.1.215 — NOT a bare string), so unbox it exactly as <see cref="SidOf"/>
    /// does. Value carries Windows backslashes; the caller normalizes. Used to target a window's sidebar when
    /// there is no session id yet (a just-created New session).</summary>
    public const string ActiveCwd = @"
const cwdOf=(el)=>{if(!el)return null;
const k=Object.keys(el).find(x=>x.startsWith('__reactFiber$'));
let f=k?el[k]:null;
for(let i=0;f&&i<12;i++,f=f.return){const p=f.memoizedProps;
if(p&&p.session&&p.session.cwd){const c=p.session.cwd;
const v=(c&&typeof c==='object'&&'v' in c)?c.v:c;
if(typeof v==='string'&&v)return v;}}
return null;};
const activeCwd=()=>cwdOf(d.querySelector('[aria-label=""Message input""]'))
||cwdOf(d.querySelector('button[class*=sendButton]'))
||cwdOf(d.querySelector('button[class*=menuButton]'));
";

    /// <summary>Defines <c>titleHit(candidate, TT)</c> — the FALLBACK comparison only. Tolerates the card
    /// title's display truncation (<see cref="Sessions"/> caps it and appends an ellipsis, which would make a
    /// bare <c>===</c> or prefix test fail against the sidebar's full name) by stripping the ellipsis and
    /// prefix-matching, with a length floor so a short stub can't match half the list.</summary>
    public const string TitleHit = @"
const titleHit=(g,TT)=>{g=(g||'').trim();if(!g||!TT)return false;
const t=TT.endsWith('…')?TT.slice(0,-1):TT;
return g===TT||g===t||(t.length>20&&g.startsWith(t));};
";

    /// <summary>Reach the Claude sidebar's nested React frame as <c>d</c>, bailing with <c>{claude:false}</c>
    /// when this webview isn't a Claude sidebar. Always the first statement of an injected script.</summary>
    public const string Frame = @"
const host=document.querySelector('iframe');const d=host&&host.contentDocument;
if(!d)return{claude:false};
";

    /// <summary>Bails with <c>{claude:false}</c> unless the frame is a Claude chat — its message input, present in either
    /// look and through a permission dialog; the new look's Sessions view and a markdown preview carry none.</summary>
    public const string Chat = @"
if(!d.querySelector('[aria-label=""Message input""]'))return{claude:false};
";

    /// <summary>Defines <c>byLabel(label)</c> — the frame's button whose <c>aria-label</c> is exactly <c>label</c>, or
    /// null. The old look's <c>Session history</c> and <c>New session</c> are such buttons; the new look has neither.</summary>
    public const string ByLabel = @"
const byLabel=l=>[...d.querySelectorAll('button')].find(b=>b.getAttribute('aria-label')===l)||null;
";

    /// <summary>Defines <c>rows()</c> — the session list's rows, the old look's dropdown or the new look's history —
    /// <c>rowOf(id)</c>, the row whose own fiber carries the id, or null, and <c>rowSoon(id)</c>, the same waited for up to
    /// 1.5 s while a list opens. Needs <see cref="SidOf"/>. Never a row's archive span, whose fiber carries no id on the
    /// shown row.</summary>
    public const string RowOf = @"
const rows=()=>[...d.querySelectorAll('button[class*=sessionItem]')];
const rowOf=(id)=>rows().find(b=>sidOf(b)===id)||null;
const rowSoon=async(id)=>{for(let i=0;i<10;i++){const r=rowOf(id);if(r)return r;await new Promise(z=>setTimeout(z,150));}return null;};
";

    /// <summary>Defines <c>typeIn(inp, text)</c> — the text inserted through <c>insertText</c>, the editor's real input
    /// events, after a draft already in the composer (caret to its end, a newline between), never over it — and
    /// <c>submit(inp)</c>: the send button, else an Enter keydown.</summary>
    public const string Compose = @"
const typeIn=(inp,text)=>{const cur=((inp.innerText||inp.textContent||'').trim());inp.focus();
const sel=d.getSelection();const r=d.createRange();r.selectNodeContents(inp);if(cur)r.collapse(false);
sel.removeAllRanges();sel.addRange(r);d.execCommand('insertText',false,(cur?'\n':'')+text);};
const submit=(inp)=>{const btn=d.querySelector('button[class*=sendButton]');
if(btn&&!btn.disabled)btn.click();
else inp.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true,cancelable:true}));};
";

    /// <summary>Defines <c>dialogButtons()</c> — the permission dialog's action buttons, in order: their class is a
    /// lowercase <c>button_&lt;hash&gt;</c>, the icon / copy / send buttons' a capital-B one.</summary>
    public const string DialogButtons = @"
const dialogButtons=()=>[...d.querySelectorAll('[class*=permissionRequest] button')].filter(b=>/(^|\s)button_/.test(b.className||''));
";

    /// <summary>Defines <c>arm(el)</c> — a pointer and mouse move over the element, then up to 2 s for it to enable,
    /// true when it did — and <c>press(button)</c>: arm, then a pointer and mouse press and release and a click event.
    /// A permission dialog's action buttons render disabled until a mouse move reaches the panel, and answer only a
    /// full press, never a bare <c>click()</c>.</summary>
    public const string Arm = @"
const at=(b,extra)=>{const r=b.getBoundingClientRect();return{bubbles:true,cancelable:true,composed:true,
clientX:r.x+r.width/2,clientY:r.y+r.height/2,button:0,pointerId:1,pointerType:'mouse',isPrimary:true,view:b.ownerDocument.defaultView,...extra};};
const arm=async(b)=>{const o=at(b);
for(const t of ['pointerover','pointerenter','pointermove'])b.dispatchEvent(new PointerEvent(t,o));
for(const t of ['mouseover','mouseenter','mousemove'])b.dispatchEvent(new MouseEvent(t,o));
const end=Date.now()+2000;while(b.disabled&&Date.now()<end)await new Promise(z=>setTimeout(z,50));
return !b.disabled;};
const press=async(b)=>{if(!await arm(b))return false;const dn=at(b,{buttons:1}),up=at(b);
b.dispatchEvent(new PointerEvent('pointerdown',dn));b.dispatchEvent(new MouseEvent('mousedown',dn));
b.dispatchEvent(new PointerEvent('pointerup',up));b.dispatchEvent(new MouseEvent('mouseup',up));
b.dispatchEvent(new MouseEvent('click',up));return true;};
";

    /// <summary>The target session as JS literals: <c>SID</c> (real id, may be '') and <c>TT</c> (cached title,
    /// fallback only).</summary>
    public static string Target(string sessionId, string title) =>
        "const SID=" + JsonSerializer.Serialize(sessionId ?? "") + ";"
      + "const TT=" + JsonSerializer.Serialize(title ?? "") + ";\n";

    /// <summary>
    /// "Is this sidebar currently showing the target session?" → sets <c>onTarget</c> and <c>via</c>.
    /// Id first; the title comparison runs ONLY when <c>activeSid()</c> resolved nothing (drift).
    /// </summary>
    public const string OnTarget = @"
const A=activeSid();
const via=A?'id':'title';
const onTarget=A?(A===SID)
 :titleHit((d.querySelector('[class*=titleText]')||{}).innerText,TT);
";
}
