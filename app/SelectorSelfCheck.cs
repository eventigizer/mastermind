using System.Linq;
using System.Text.Json;

namespace Mastermind;

/// <summary>
/// #7 — CDP selector self-check. When a Claude-extension update renames the DOM classes, every CDP action
/// (switch / send / interrupt / per-prompt allow-deny) silently dies — you click and nothing happens. This
/// confirms the load-bearing, ALWAYS-present selectors still resolve in a live Claude chat, so a rename is
/// LOUD (a warning in the log) instead of silent. It only checks the selectors that exist in every state — the
/// permission-dialog / stop selectors and the new look's history rows are live-state-only and can't be probed
/// when nothing's pending or open.
///
/// Each chat is checked against its own look, told from its DOM (<c>Session history</c> in the panel is the old look):
/// the old look's actions key on in-panel buttons, the new look's on the chat's view-title actions on its window page.
/// </summary>
internal static class SelectorSelfCheck
{
    // Always-present anchors per look. Live-state-only ones (permissionRequest, the sendButton-as-stop, the new look's
    // history rows) are intentionally out — their absence on an idle chat is normal, not drift.
    private static readonly string[] Shared = { "titleText", "sendButton", "menuButton", "sessionId" };
    private static readonly string[] NewLookActions = { "Session History", "New Session" };
    private static readonly Dictionary<string, string[]> Required = new()
    {
        ["old"] = Shared.Concat(new[] { "sessionHistory", "newSession" }).ToArray(),
        ["new"] = Shared.Concat(NewLookActions).ToArray(),
    };

    /// <summary>One line per problem (missing selector, or "can't check" when the port's off / no chat is rendered);
    /// empty list = every rendered look's anchors resolved. Best-effort and read-only (no clicks).</summary>
    public static async Task<List<string>> RunAsync()
    {
        var targets = await CdpClient.ListTargets();
        if (targets.Count == 0) return new() { "selector self-check skipped — debug port off" };

        // A selector found in ANY rendered chat of its look counts as present (a backgrounded chat may be absent
        // from CDP entirely, and a hidden one's view shows no actions; that's not a rename).
        var present = new Dictionary<string, HashSet<string>>();
        foreach (var wv in CdpSwitcher.Webviews(targets))
        {
            var v = await CdpClient.Eval(wv.Ws, CheckJs);
            if (v is not JsonElement el || el.ValueKind != JsonValueKind.Object) continue;
            if (!Json.Flag(el, "claude")) continue;
            var look = Json.Str(el, "look");
            if (!present.TryGetValue(look, out var found)) present[look] = found = new();
            if (el.TryGetProperty("ok", out var ok)) found.UnionWith(Json.Strings(ok));
            if (look == "new" && CdpSwitcher.PageOf(targets, wv) is { Ws.Length: > 0 } page)
                found.UnionWith(await CdpSwitcher.ViewActionsShown(page, NewLookActions));
        }

        if (present.Count == 0)
            return new() { "selector self-check skipped — no Claude chat rendered (open a Claude panel)" };

        return present.SelectMany(p => Required[p.Key].Where(r => !p.Value.Contains(r)).Select(m => m == "sessionId"
            ? $"CDP session-id path MISSING ({p.Key} look) — every action has silently fallen back to matching by NAME "
              + "(not rename- or duplicate-proof). Claude Code changed its panel — update Mastermind"
            : $"CDP selector MISSING ({p.Key} look): '{m}' — Claude extension renamed its DOM? fix in CdpSwitcher/CdpInjector"))
            .ToList();
    }

    // `sessionId` is not a DOM selector but the React-fiber path every CDP action identifies a session by
    // (CdpJs.SidOf). It drifts independently of the class names, and its loss silently demotes every action to
    // name matching — so it is checked here alongside them.
    private const string CheckJs = "(()=>{" + CdpJs.Frame + CdpJs.Chat + CdpJs.ByLabel + @"
const look=byLabel('Session history')?'old':'new';
const ok=[];
if(d.querySelector('[class*=titleText]'))ok.push('titleText');
if(d.querySelector('button[class*=sendButton]'))ok.push('sendButton');
if(d.querySelector('button[class*=menuButton]'))ok.push('menuButton');
if(look==='old'){ok.push('sessionHistory');if(byLabel('New session'))ok.push('newSession');}
" + CdpJs.SidOf + @"
if(activeSid())ok.push('sessionId');
return{claude:true,look,ok};})()";
}
