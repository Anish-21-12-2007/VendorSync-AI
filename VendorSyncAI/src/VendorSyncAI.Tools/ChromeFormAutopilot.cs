using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VendorSyncAI.Core;

namespace VendorSyncAI.Tools;

public sealed record AutopilotFormField(
    string FieldId,
    string Label,
    string Kind,
    string CurrentValue,
    bool Required,
    IReadOnlyList<string> Options,
    string? Accept = null);

public sealed record AutopilotPageInspection(
    string Url,
    string Title,
    bool IsGoogleForm,
    bool RequiresSignIn,
    IReadOnlyList<AutopilotFormField> Fields);

public sealed record AutopilotFillResult(
    string FieldId,
    string Label,
    string AppliedValue,
    bool Verified,
    string Message);

public sealed record AutopilotSubmitResult(
    bool Clicked,
    string Url,
    string Title,
    string StatusText);

public sealed class ChromeFormAutopilot : IDisposable
{
    private readonly object gate = new();
    private readonly string? userDataDir;
    public bool Persistent { get; init; }
    private DirectoryInfo? temporaryProfile;
    private Process? chromeProcess;
    private ClientWebSocket? cdpSocket;
    private string? targetSession;
    private int nextMessageId;
    private bool disposed;

    public bool IsConnected
    {
        get
        {
            lock (gate)
                return !disposed && cdpSocket is { State: WebSocketState.Open } &&
                    (targetSession != null || chromeProcess is { HasExited: false });
        }
    }

    public string? CurrentUrl { get; private set; }
    public string? CurrentTitle { get; private set; }

    internal Task<string?> ChoiceStateAsync(CancellationToken ct) => EvaluateStringAsync("""
        JSON.stringify(Array.from(document.querySelectorAll('[role=radio]')).map(r=>{
            const rect=r.getBoundingClientRect(), at=document.elementFromPoint(rect.x+rect.width/2, rect.y+rect.height/2);
            return [r.getAttribute('aria-checked'),r.getAttribute('aria-disabled'),r.contains(at),at?.tagName];
        }))
        """, ct);

    public ChromeFormAutopilot(string? userDataDir = null)
    {
        this.userDataDir = string.IsNullOrWhiteSpace(userDataDir) ? null : Path.GetFullPath(userDataDir);
    }

    public async Task<AutopilotPageInspection> NavigateAndInspectAsync(string rawUrl, CancellationToken cancellation = default,
        string? preferredProfile = null, string? localStatePath = null)
    {
        var uri = BrowserAutomationService.ValidateBrowserUri(rawUrl);
        CurrentUrl = null;
        await OpenFormTabAsync(uri, preferredProfile, localStatePath, cancellation).ConfigureAwait(false);
        await NavigateTabAsync(uri, cancellation).ConfigureAwait(false);

        // Wait for document readiness and dynamic form rendering (Google Forms / SPAs).
        for (int i = 0; i < 30; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            string? ready = await EvaluateStringAsync(
                "document.readyState + '|' + document.querySelectorAll('input,textarea,select,[role=\"listitem\"],[role=\"textbox\"],[role=\"radio\"]').length",
                cancellation).ConfigureAwait(false);
            if (ready != null && ready.StartsWith("complete|", StringComparison.Ordinal))
            {
                if (int.TryParse(ready["complete|".Length..], out int count) && count > 0)
                    break;
            }
            await Task.Delay(180, cancellation).ConfigureAwait(false);
        }

        // Google renders disabled radio controls before its handlers load.
        if (uri.Host == "docs.google.com")
        {
            for (int i = 0; i < 80; i++)
            {
                var ready = await EvaluateStringAsync("""
                    (() => {
                      const radios = document.querySelectorAll('[role=radio]');
                      return document.readyState === 'complete' &&
                        (!radios.length || Array.from(radios).some(r => r.getAttribute('aria-disabled') !== 'true')) ? 'ready' : 'loading';
                    })()
                    """, cancellation).ConfigureAwait(false);
                if (ready == "ready") break;
                await Task.Delay(200, cancellation).ConfigureAwait(false);
            }
        }
        await Task.Delay(350, cancellation).ConfigureAwait(false);

        var inspection = await InspectCurrentPageAsync(cancellation).ConfigureAwait(false);
        if (new Uri(inspection.Url).Host == "accounts.google.com")
            return inspection with { RequiresSignIn = true, Fields = [] };
        var loaded = new Uri(inspection.Url);
        bool shortForm = uri is { Scheme: "https", Host: "forms.gle" } && loaded is { Scheme: "https", Host: "docs.google.com" } &&
            loaded.AbsolutePath.StartsWith("/forms/", StringComparison.Ordinal);
        if ((!shortForm && !MatchesDestination(uri, loaded)) || string.IsNullOrWhiteSpace(inspection.Title))
            throw new RejectedRequest("Could not verify the requested form URL and title. Review the tab in Chrome.");
        return inspection;
    }

    public async Task<AutopilotPageInspection> InspectCurrentPageAsync(CancellationToken cancellation = default)
    {
        EnsureActiveSession();
        string rawJson = await EvaluateStringAsync(BuildInspectFormScript(), cancellation).ConfigureAwait(false)
            ?? throw new RejectedRequest("Could not inspect form fields in the active Chrome tab.");

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        string url = root.GetProperty("url").GetString() ?? "";
        string title = root.GetProperty("title").GetString() ?? "";
        bool isGoogleForm = root.TryGetProperty("isGoogleForm", out var gf) && gf.ValueKind == JsonValueKind.True;
        bool requiresSignIn = root.TryGetProperty("requiresSignIn", out var rs) && rs.ValueKind == JsonValueKind.True;

        var fields = new List<AutopilotFormField>();
        if (root.TryGetProperty("fields", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string id = item.GetProperty("fieldId").GetString() ?? "";
                string label = item.GetProperty("label").GetString() ?? "";
                string kind = item.GetProperty("kind").GetString() ?? "text";
                string val = item.GetProperty("currentValue").GetString() ?? "";
                bool req = item.TryGetProperty("required", out var rp) && rp.ValueKind == JsonValueKind.True;
                string? accept = item.TryGetProperty("accept", out var ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() : null;
                var options = new List<string>();
                if (item.TryGetProperty("options", out var op) && op.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in op.EnumerateArray())
                    {
                        if (o.GetString() is { Length: > 0 } opt)
                            options.Add(opt);
                    }
                }
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(label))
                    fields.Add(new AutopilotFormField(id, label, kind, val, req, options, accept));
            }
        }

        CurrentUrl = url;
        CurrentTitle = title;
        return new AutopilotPageInspection(url, title, isGoogleForm, requiresSignIn, fields);
    }

    public async Task<AutopilotFillResult> FillFieldAsync(AutopilotFormField field, string value, CancellationToken cancellation = default)
    {
        EnsureActiveSession();
        await VerifyTabAsync(cancellation).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(field.FieldId))
            throw new RejectedRequest("Missing form field identifier.");

        if (field.Kind == "file")
            return await FillFileInputAsync(field, value, cancellation).ConfigureAwait(false);

        if (field.Kind == "google_select")
            return await FillGoogleListboxAsync(field, value, cancellation).ConfigureAwait(false);

        string idJson = JsonSerializer.Serialize(field.FieldId);
        string valJson = JsonSerializer.Serialize(value ?? "");
        string kindJson = JsonSerializer.Serialize(field.Kind);

        string script = $$"""
            (readOnly => {
              const qid = {{idJson}};
              const value = {{valJson}};
              const kind = {{kindJson}};
              const target = document.querySelector(`[data-vendorsyncai-qid="${qid}"]`);
              if (!target) return JSON.stringify({ ok: false, verified: false, msg: 'Element not found' });

              if (!readOnly) try { target.scrollIntoView({ behavior: 'instant', block: 'center' }); } catch {}
              const highlight = (el) => {
                try {
                  const prev = el.style.outline;
                  el.style.outline = '2px solid #4F46E5';
                  setTimeout(() => { try { el.style.outline = prev; } catch {} }, 1200);
                } catch {}
              };

              if (kind === 'text' || kind === 'textarea' || kind === 'date') {
                const input = target.matches('input,textarea') ? target : target.querySelector('input,textarea');
                if (!input) return JSON.stringify({ ok: false, verified: false, msg: 'Input not found' });
                if (input.disabled || input.readOnly || input.type === 'password')
                  return JSON.stringify({ok:false,verified:false,msg:'Not editable'});
                if (readOnly) return JSON.stringify({ok:true, verified:input.isConnected && input.value === value &&
                  input.validity.valid && input.getAttribute('aria-invalid') !== 'true'});
                highlight(input);
                input.focus();
                const proto = input.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                if (setter) setter.call(input, value);
                else input.value = value;
                input.dispatchEvent(new Event('input', { bubbles: true }));
                input.dispatchEvent(new Event('change', { bubbles: true }));
                let blurred = false;
                const onBlur = () => { blurred = true; };
                input.addEventListener('blur', onBlur, {once:true});
                input.blur();
                if (!blurred) input.dispatchEvent(new FocusEvent('blur', {bubbles:true}));
                const readBack = String(input.value || '');
                return JSON.stringify({ ok: true, verified: readBack === value, msg: readBack === value ? 'Filled' : 'Value mismatch after set' });
              }

              if (kind === 'select') {
                const sel = target.matches('select') ? target : target.querySelector('select');
                if (!sel) return JSON.stringify({ ok: false, verified: false, msg: 'Select not found' });
                if (!readOnly) { highlight(sel); sel.focus(); }
                const wanted = value.trim().toLowerCase();
                let chosen = null;
                for (const opt of sel.options) {
                  if ((opt.value || '').trim().toLowerCase() === wanted || (opt.text || '').trim().toLowerCase() === wanted) {
                    chosen = opt;
                    break;
                  }
                }
                if (!chosen) {
                  for (const opt of sel.options) {
                    if ((opt.text || '').toLowerCase().includes(wanted) || (opt.value || '').toLowerCase().includes(wanted)) {
                      chosen = opt;
                      break;
                    }
                  }
                }
                if (!chosen) return JSON.stringify({ ok: false, verified: false, msg: 'Option not found: ' + value });
                if (readOnly) return JSON.stringify({ok:true,verified:sel.value === chosen.value && chosen.selected});
                sel.value = chosen.value;
                chosen.selected = true;
                sel.dispatchEvent(new Event('input', { bubbles: true }));
                sel.dispatchEvent(new Event('change', { bubbles: true }));
                return JSON.stringify({ ok: true, verified: sel.value === chosen.value, msg: 'Selected ' + chosen.text });
              }

              if (kind === 'radio' || kind === 'checkbox') {
                const selector = '[role="' + kind + '"],input[type="' + kind + '"]';
                const controls = target.matches(selector) ? [target] : Array.from(target.querySelectorAll(selector));
                const label = el => (el.getAttribute('data-answer-value') || el.getAttribute('data-value') ||
                  el.getAttribute('aria-label') || el.value || el.innerText || '').trim().toLowerCase();
                const checked = el => el instanceof HTMLInputElement ? el.checked : el.getAttribute('aria-checked') === 'true';
                const wanted = value.trim().toLowerCase();
                const parts = kind === 'radio' || controls.some(el => label(el) === wanted)
                  ? [wanted] : wanted.split(',').map(s => s.trim()).filter(Boolean);
                const selected = new Set();
                for (const part of parts) {
                  const matches = controls.filter(el => label(el) === part);
                  if (matches.length === 1) selected.add(matches[0]);
                  else if (controls.length === 1 && ['yes','true','checked'].includes(part)) selected.add(controls[0]);
                  else if (!(kind === 'checkbox' && controls.length === 1 && ['no','false','unchecked'].includes(part)))
                    return JSON.stringify({ok:false, verified:false, msg:'Unknown or ambiguous option'});
                }
                if (!controls.length || !parts.length) return JSON.stringify({ok:false, verified:false, msg:'No options'});
                if (!readOnly) {
                  for (const el of controls) {
                    if (checked(el) === selected.has(el) || (kind === 'radio' && !selected.has(el))) continue;
                    if (el.disabled || el.getAttribute('aria-disabled') === 'true') continue;
                    el.scrollIntoView({behavior:'instant',block:'center'});
                    highlight(el);
                    el.focus({preventScroll:true});
                    el.click();
                    el.blur();
                  }
                }
                const verified = controls.every(el => el.isConnected && checked(el) === selected.has(el));
                return JSON.stringify({ok:true, verified, msg:verified ? 'Selection verified' : 'Selection mismatch'});
              }

              return JSON.stringify({ ok: false, verified: false, msg: 'Unsupported field kind: ' + kind });
            })
            """;

        string raw = await EvaluateStringAsync(script + "(false)", cancellation).ConfigureAwait(false)
            ?? "{\"ok\":false,\"verified\":false,\"msg\":\"No script response\"}";
        using var doc = JsonDocument.Parse(raw);
        bool ok = doc.RootElement.TryGetProperty("ok", out var okProp) && okProp.GetBoolean();
        bool verified = doc.RootElement.TryGetProperty("verified", out var vProp) && vProp.GetBoolean();
        string msg = doc.RootElement.TryGetProperty("msg", out var mProp) ? mProp.GetString() ?? "" : "";

        if (ok && field.Kind == "radio")
        {
            verified = false;
            string wanted = JsonSerializer.Serialize((value ?? "").Trim().ToLowerInvariant());
            // Hydration and validation can shift the page. Re-measure the exact
            // option after layout settles, then verify the checked state.
            for (int attempt = 0; attempt < 5 && !verified; attempt++)
            {
                await Task.Delay(160, cancellation).ConfigureAwait(false);
                string? state = await EvaluateStringAsync($$"""
                    (() => {
                      const group = document.querySelector('[data-vendorsyncai-qid="' + {{idJson}} + '"]');
                      const option = Array.from(group?.querySelectorAll('[role="radio"],input[type="radio"]') || [])
                        .find(r => (r.getAttribute('data-value') || r.getAttribute('aria-label') || r.value || r.innerText || '').trim().toLowerCase() === {{wanted}});
                      if (!option) return "missing";
                      if (option.checked || option.getAttribute('aria-checked') === 'true') return 'checked';
                      option.scrollIntoView({behavior:'instant', block:'center'});
                      const rect = option.getBoundingClientRect();
                      const x = rect.left + rect.width / 2, y = rect.top + rect.height / 2;
                      if (!option.contains(document.elementFromPoint(x,y))) return 'obscured';
                      option.focus({preventScroll:true});
                      return JSON.stringify([x,y,document.activeElement === option ? 1 : 0]);
                    })()
                    """, cancellation).ConfigureAwait(false);
                if (state == "checked") { verified = true; msg = "Selected radio"; break; }
                if (string.IsNullOrEmpty(state) || !state.StartsWith('['))
                {
                    msg = state == "missing" ? "Option not found" : "Option obscured";
                    continue;
                }
                if (attempt == 4) break;
                var point = JsonSerializer.Deserialize<double[]>(state)!;
                if (attempt % 2 == 0 && point[2] == 1)
                {
                    foreach (string type in new[] { "keyDown", "keyUp" })
                        await SendCdpAsync("Input.dispatchKeyEvent", new { type, code = "Space", key = " ", windowsVirtualKeyCode = 32 }, cancellation).ConfigureAwait(false);
                    continue;
                }
                foreach (string type in new[] { "mousePressed", "mouseReleased" })
                    await SendCdpAsync("Input.dispatchMouseEvent", new { type, x = point[0], y = point[1], button = "left", clickCount = 1 }, cancellation).ConfigureAwait(false);
            }
        }

        if (ok)
        {
            // Re-query the page after blur and validation. A successful setter/click is not evidence of a fill.
            await Task.Delay(250, cancellation).ConfigureAwait(false);
            await VerifyTabAsync(cancellation).ConfigureAwait(false);
            using var check = JsonDocument.Parse(await EvaluateStringAsync(script + "(true)", cancellation)
                .ConfigureAwait(false) ?? "{}");
            verified = check.RootElement.TryGetProperty("verified", out var flag) && flag.GetBoolean();
            msg = verified ? "Verified in Chrome" : "DOM readback did not match";
        }
        return new AutopilotFillResult(field.FieldId, field.Label, value ?? "", ok && verified, msg);
    }

    private async Task<AutopilotFillResult> FillGoogleListboxAsync(AutopilotFormField field, string value, CancellationToken cancellation)
    {
        string idJson = JsonSerializer.Serialize(field.FieldId);
        string valJson = JsonSerializer.Serialize(value.Trim());

        // Open the Google Forms dropdown.
        await EvaluateStringAsync($$"""
            (() => {
              const qid = {{idJson}};
              const box = document.querySelector(`[data-vendorsyncai-qid="${qid}"]`);
              if (!box) return 'MISSING';
              box.scrollIntoView({ behavior: 'instant', block: 'center' });
              const trigger = box.querySelector('[role="listbox"]') || box;
              trigger.click();
              return 'OPENED';
            })()
            """, cancellation).ConfigureAwait(false);

        await Task.Delay(250, cancellation).ConfigureAwait(false);

        string res = await EvaluateStringAsync($$"""
            (() => {
              const wanted = {{valJson}}.toLowerCase();
              const options = Array.from(document.querySelectorAll('[role="option"]')).filter(o => o.getClientRects().length);
              let chosen = options.find(o => {
                const t = (o.getAttribute('data-value') || o.innerText || '').trim().toLowerCase();
                return t && t !== 'choose' && t === wanted;
              });
              if (!chosen) return 'OPTION_NOT_FOUND';
              chosen.click();
              return 'SELECTED:' + (chosen.getAttribute('data-value') || chosen.innerText || '').trim();
            })()
            """, cancellation).ConfigureAwait(false) ?? "FAILED";

        await Task.Delay(250, cancellation).ConfigureAwait(false);
        await VerifyTabAsync(cancellation).ConfigureAwait(false);
        var selected = await EvaluateStringAsync($$"""
            (() => {
              const box = document.querySelector('[data-vendorsyncai-qid="' + {{idJson}} + '"]');
              const option = box?.querySelector('[role="option"][aria-selected="true"]');
              return option ? (option.getAttribute('data-value') || option.innerText || '').trim() : '';
            })()
            """, cancellation).ConfigureAwait(false);
        bool verified = res.StartsWith("SELECTED:", StringComparison.Ordinal) &&
            string.Equals(value.Trim(), selected, StringComparison.OrdinalIgnoreCase);
        return new AutopilotFillResult(field.FieldId, field.Label, value, verified,
            verified ? "Selection verified" : "Could not verify selection");
    }

    private async Task<AutopilotFillResult> FillFileInputAsync(AutopilotFormField field, string filePath, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new AutopilotFillResult(field.FieldId, field.Label, filePath, false, "File path does not exist.");

        string fullPath = Path.GetFullPath(filePath);
        if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            return new AutopilotFillResult(field.FieldId, field.Label, filePath, false, "Reparse point files are not allowed.");

        var docNode = await SendCdpAsync("DOM.getDocument", new { depth = 1 }, cancellation).ConfigureAwait(false);
        int rootId = docNode.GetProperty("root").GetProperty("nodeId").GetInt32();
        var query = await SendCdpAsync("DOM.querySelector", new
        {
            nodeId = rootId,
            selector = $"[data-vendorsyncai-qid=\"{field.FieldId}\"]"
        }, cancellation).ConfigureAwait(false);

        int nodeId = query.TryGetProperty("nodeId", out var nid) ? nid.GetInt32() : 0;
        if (nodeId <= 0)
            return new AutopilotFillResult(field.FieldId, field.Label, fullPath, false, "File input node not found.");

        await SendCdpAsync("DOM.setFileInputFiles", new
        {
            nodeId,
            files = new[] { fullPath }
        }, cancellation).ConfigureAwait(false);

        await VerifyTabAsync(cancellation).ConfigureAwait(false);
        var result = await EvaluateStringAsync($$"""
            (() => {
              const input = document.querySelector('[data-vendorsyncai-qid="' + {{JsonSerializer.Serialize(field.FieldId)}} + '"]');
              const file = input?.files?.[0];
              return file?.name === {{JsonSerializer.Serialize(Path.GetFileName(fullPath))}} &&
                file.size === {{new FileInfo(fullPath).Length}} ? 'match' : 'mismatch';
            })()
            """, cancellation).ConfigureAwait(false);
        return new AutopilotFillResult(field.FieldId, field.Label, Path.GetFileName(fullPath), result == "match",
            result == "match" ? "Verified attachment" : "Could not verify attachment");
    }

    public async Task<AutopilotSubmitResult> SubmitFormAsync(CancellationToken cancellation = default)
    {
        EnsureActiveSession();
        await VerifyTabAsync(cancellation).ConfigureAwait(false);
        string raw = await EvaluateStringAsync("""
            (() => {
              const btn = document.querySelector('form button[type="submit"], form input[type="submit"], button[type="submit"]')
                || Array.from(document.querySelectorAll('[role="button"], button')).find(b => {
                  const t = (b.innerText || b.getAttribute('aria-label') || '').trim().toLowerCase();
                  return t === 'submit' || t === 'send' || t.startsWith('submit ');
                });
              if (!btn) return JSON.stringify({ clicked: false, url: location.href, title: document.title, status: 'No submit button found.' });
              btn.scrollIntoView({ behavior: 'instant', block: 'center' });
              btn.click();
              return JSON.stringify({ clicked: true, url: location.href, title: document.title, status: 'Submitted' });
            })()
            """, cancellation).ConfigureAwait(false) ?? "{\"clicked\":false}";

        await Task.Delay(900, cancellation).ConfigureAwait(false);
        string afterJson = await EvaluateStringAsync("""
            (() => {
              const err = document.querySelector('#error-banner:not([hidden]), [role="alert"]');
              const ok = document.querySelector('#success-banner:not([hidden]), .freebirdFormviewerViewResponseConfirmationMessage, [role="status"]:not([hidden])');
              const body = (document.body?.innerText || '').slice(0, 600);
              const status = ok?.innerText?.trim() || err?.innerText?.trim() || (body.includes('response has been recorded') ? 'Your response has been recorded.' : 'Submitted');
              return JSON.stringify({ url: location.href, title: document.title || '', status });
            })()
            """, cancellation).ConfigureAwait(false) ?? "{}";

        using var initial = JsonDocument.Parse(raw);
        using var after = JsonDocument.Parse(afterJson);
        bool clicked = initial.RootElement.TryGetProperty("clicked", out var c) && c.GetBoolean();
        string url = after.RootElement.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        string title = after.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        string status = after.RootElement.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
        return new AutopilotSubmitResult(clicked, url, title, status);
    }

    internal static string BuildInspectFormScript() => """
        (() => {
          const url = document.location.href || '';
          const title = document.title || '';
          const isGoogleForm = url.includes('docs.google.com/forms') || Boolean(document.querySelector('form[action*="formResponse"]'));
          const bodyText = document.body ? (document.body.innerText || '') : '';
          const requiresSignIn = isGoogleForm && /sign in to continue|sign in to google/i.test(bodyText) &&
            document.querySelectorAll('[role="listitem"] input, [role="listitem"] textarea, [role="listitem"] [role="radio"]').length === 0;

          // Clear previous markers
          document.querySelectorAll('[data-vendorsyncai-qid]').forEach(el => el.removeAttribute('data-vendorsyncai-qid'));

          const fields = [];
          let seq = 0;
          const seenElements = new Set();

          const cleanLabel = (raw) => String(raw || '')
            .replace(/\s+/g, ' ')
            .replace(/\*\s*$/, '')
            .replace(/\s*\(required\)\s*$/i, '')
            .trim();

          const isVisible = (el) => {
            if (!el || el.nodeType !== 1) return false;
            const st = window.getComputedStyle(el);
            if (st && (st.display === 'none' || st.visibility === 'hidden')) return false;
            if (el.type === 'hidden') return false;
            return el.getClientRects().length > 0 || el.type === 'file';
          };

          if (isGoogleForm) {
            const items = Array.from(document.querySelectorAll('[role="listitem"]'));
            for (const item of items) {
              const heading = item.querySelector('[role="heading"], .M7eMe, .HoXoMd');
              const label = cleanLabel(heading ? heading.innerText : '');
              if (!label) continue;
              const required = Boolean(item.querySelector('[aria-label*="Required"], .vnumgf'));

              const radioGroup = item.querySelector('[role="radiogroup"]');
              const radios = Array.from(item.querySelectorAll('[role="radio"]'));
              if (radios.length > 0) {
                const qid = 'q_' + (seq++);
                (radioGroup || item).setAttribute('data-vendorsyncai-qid', qid);
                const opts = radios.map(r => cleanLabel(r.getAttribute('data-value') || r.getAttribute('aria-label') || r.innerText)).filter(Boolean);
                const checked = radios.find(r => r.getAttribute('aria-checked') === 'true');
                const cur = checked ? cleanLabel(checked.getAttribute('data-value') || checked.getAttribute('aria-label') || checked.innerText) : '';
                fields.push({ fieldId: qid, label, kind: 'radio', currentValue: cur, required, options: opts });
                radios.forEach(r => seenElements.add(r));
                continue;
              }

              const checks = Array.from(item.querySelectorAll('[role="checkbox"]'));
              if (checks.length > 0) {
                const qid = 'q_' + (seq++);
                item.setAttribute('data-vendorsyncai-qid', qid);
                const opts = checks.map(c => cleanLabel(c.getAttribute('data-answer-value') || c.getAttribute('aria-label') || c.innerText)).filter(Boolean);
                const cur = checks.filter(c => c.getAttribute('aria-checked') === 'true')
                  .map(c => cleanLabel(c.getAttribute('data-answer-value') || c.getAttribute('aria-label') || c.innerText)).join(', ');
                fields.push({ fieldId: qid, label, kind: 'checkbox', currentValue: cur, required, options: opts });
                checks.forEach(c => seenElements.add(c));
                continue;
              }

              const listbox = item.querySelector('[role="listbox"]');
              if (listbox) {
                const qid = 'q_' + (seq++);
                item.setAttribute('data-vendorsyncai-qid', qid);
                const opts = Array.from(listbox.querySelectorAll('[role="option"]'))
                  .map(o => cleanLabel(o.getAttribute('data-value') || o.innerText))
                  .filter(o => o && o.toLowerCase() !== 'choose');
                const selected = listbox.querySelector('[role="option"][aria-selected="true"]');
                const cur = selected ? cleanLabel(selected.getAttribute('data-value') || selected.innerText) : '';
                fields.push({ fieldId: qid, label, kind: 'google_select', currentValue: cur.toLowerCase() === 'choose' ? '' : cur, required, options: opts });
                seenElements.add(listbox);
                continue;
              }

              const textarea = item.querySelector('textarea');
              if (textarea && isVisible(textarea)) {
                const qid = 'q_' + (seq++);
                textarea.setAttribute('data-vendorsyncai-qid', qid);
                seenElements.add(textarea);
                fields.push({ fieldId: qid, label, kind: 'textarea', currentValue: String(textarea.value || ''), required, options: [] });
                continue;
              }

              const input = item.querySelector('input:not([type="hidden"]):not([type="password"]):not([type="file"])');
              if (input && isVisible(input)) {
                const qid = 'q_' + (seq++);
                input.setAttribute('data-vendorsyncai-qid', qid);
                seenElements.add(input);
                fields.push({ fieldId: qid, label, kind: input.type === 'date' ? 'date' : 'text', currentValue: String(input.value || ''), required, options: [] });
                continue;
              }
            }
          }

          // Generic HTML form controls
          const controls = Array.from(document.querySelectorAll('input, textarea, select'));
          for (const el of controls) {
            if (seenElements.has(el) || !isVisible(el)) continue;
            const tag = el.tagName.toLowerCase();
            const type = tag === 'input' ? (el.type || 'text').toLowerCase() : tag;
            if (['hidden', 'submit', 'button', 'reset', 'image', 'password'].includes(type)) continue;

            let label = '';
            if (el.id) {
              const lbl = document.querySelector(`label[for="${CSS.escape(el.id)}"]`);
              if (lbl) label = cleanLabel(lbl.innerText);
            }
            if (!label) {
              const parentLabel = el.closest('label');
              if (parentLabel) label = cleanLabel(parentLabel.innerText);
            }
            if (!label) {
              label = cleanLabel(el.getAttribute('aria-label') || el.getAttribute('placeholder') || el.getAttribute('name') || el.id || '');
              if (label && label.includes('_') && !label.includes(' '))
                label = label.replaceAll('_', ' ');
            }
            if (!label) continue;

            const qid = 'q_' + (seq++);
            el.setAttribute('data-vendorsyncai-qid', qid);
            seenElements.add(el);

            if (tag === 'select') {
              const opts = Array.from(el.options).map(o => cleanLabel(o.text || o.value)).filter(t => t && !/^select\b/i.test(t));
              const cur = el.selectedIndex > 0 && el.options[el.selectedIndex] ? cleanLabel(el.options[el.selectedIndex].text || el.options[el.selectedIndex].value) : '';
              fields.push({ fieldId: qid, label, kind: 'select', currentValue: cur, required: Boolean(el.required), options: opts });
            } else if (type === 'file') {
              fields.push({ fieldId: qid, label, kind: 'file', currentValue: el.files && el.files[0] ? el.files[0].name : '', required: Boolean(el.required), options: [], accept: el.getAttribute('accept') || '' });
            } else if (type === 'radio' || type === 'checkbox') {
              fields.push({ fieldId: qid, label, kind: type, currentValue: el.checked ? 'true' : '', required: Boolean(el.required), options: [] });
            } else {
              fields.push({ fieldId: qid, label, kind: tag === 'textarea' ? 'textarea' : type === 'date' ? 'date' : 'text', currentValue: String(el.value || ''), required: Boolean(el.required), options: [] });
            }
          }

          return JSON.stringify({ url, title, isGoogleForm, requiresSignIn, fields });
        })()
        """;

    internal static bool MatchesDestination(Uri expected, Uri actual)
    {
        if (expected.GetLeftPart(UriPartial.Path).TrimEnd('/') != actual.GetLeftPart(UriPartial.Path).TrimEnd('/'))
            return false;
        var requested = System.Web.HttpUtility.ParseQueryString(expected.Query);
        var loaded = System.Web.HttpUtility.ParseQueryString(actual.Query);
        return requested.AllKeys.All(k => k == "usp" && expected.Host == "docs.google.com" ||
            requested[k] == loaded[k]);
    }

    private async Task NavigateTabAsync(Uri uri, CancellationToken cancellation)
    {
        await SendCdpAsync("Page.bringToFront", new { }, cancellation).ConfigureAwait(false);
        var nav = await SendCdpAsync("Page.navigate", new { url = uri.AbsoluteUri }, cancellation).ConfigureAwait(false);
        if (nav.TryGetProperty("errorText", out _))
            throw new RejectedRequest("Chrome could not load the selected page.", FailureKind.Execution);
    }

    public static async Task<string?> OpenAndVerifyAsync(string? profile, string url, string? localState, CancellationToken cancellation)
    {
        using var tab = new ChromeFormAutopilot();
        return await tab.VerifyNavigationAsync(profile, url, localState, cancellation).ConfigureAwait(false);
    }

    internal async Task<string?> VerifyNavigationAsync(string? profile, string url, string? localState, CancellationToken cancellation)
    {
        var uri = BrowserAutomationService.ValidateBrowserUri(url);
        try
        {
            await ConnectProfileTabAsync(profile, uri, localState, cancellation).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            await NavigateTabAsync(uri, timeout.Token).ConfigureAwait(false);
            for (int i = 0; i < 80; i++)
            {
                string? raw = await EvaluateStringAsync(
                    "JSON.stringify({url:document.location.href,title:document.title,ready:document.readyState})",
                    timeout.Token).ConfigureAwait(false);
                if (raw != null)
                {
                    using var doc = JsonDocument.Parse(raw);
                    var page = doc.RootElement;
                    if (page.GetProperty("ready").GetString() == "complete" &&
                        Uri.TryCreate(page.GetProperty("url").GetString(), UriKind.Absolute, out var actual))
                    {
                        CurrentUrl = actual.AbsoluteUri;
                        CurrentTitle = page.GetProperty("title").GetString();
                        if (actual.Host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase) &&
                            actual.AbsolutePath.StartsWith("/sorry/", StringComparison.Ordinal))
                            return "Google requested a human check. Complete it in Chrome before retrying.";
                        if (!string.IsNullOrWhiteSpace(CurrentTitle) && MatchesDestination(uri, actual)) return null;
                    }
                }
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (RejectedRequest ex) { return ex.Message; }
        catch (Exception ex) when (!cancellation.IsCancellationRequested && ex is WebSocketException or OperationCanceledException) { }
        return "Chrome navigation could not be verified. Review the requested tab.";
    }

    internal async Task<bool> CheckIsolatedProfileAsync(string directory, CancellationToken token)
    {
        // Called exclusively on a disposable live-check tab after URL/title verification.
        await SendCdpAsync("Page.navigate", new { url = "chrome://version/" }, token).ConfigureAwait(false);
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(100, token).ConfigureAwait(false);
            string? name = await EvaluateStringAsync("""
                location.href === 'chrome://version/' ? document.querySelector('#profile_path')?.textContent?.trim().split('\\').pop() : ''
                """, token).ConfigureAwait(false);
            if (name == directory) return true;
        }
        return false;
    }

    private async Task VerifyTabAsync(CancellationToken cancellation)
    {
        // Forms may update the fragment or tracking parameters after a click.
        string? current = await EvaluateStringAsync("document.location.href", cancellation).ConfigureAwait(false);
        if (CurrentUrl == null || !Uri.TryCreate(current, UriKind.Absolute, out var actual) ||
            !MatchesDestination(new Uri(CurrentUrl), actual))
            throw new RejectedRequest("The form tab changed. Analyze it again.");
    }

    // Chrome's regular profile requires the user's remote debugging opt-in. Never
    // copy profile data, attach to the first available tab, or own this process.
    private async Task ConnectProfileTabAsync(string? profileName, Uri uri, string? localState, CancellationToken cancellation)
    {
        await CloseConnectionOnlyAsync().ConfigureAwait(false);
        signedIn = true;
        string directory = localState == null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data")
            : Path.GetDirectoryName(Path.GetFullPath(localState))!;
        string file = Path.Combine(directory, "DevToolsActivePort");
        const string consent = "To verify in Chrome, enable remote debugging at chrome://inspect/#remote-debugging, retry and allow the connection.";
        if (!File.Exists(file))
        {
            ChromeLauncher.LaunchVisible(profileName, uri.AbsoluteUri, localState, cancellation);
            throw new RejectedRequest("Launched Chrome without DOM verification. " + consent);
        }
        var expected = profileName == null ? null : ChromeLauncher.ResolveProfile(profileName, localState).ProfileDirectory
            ?? throw new RejectedRequest("The requested Chrome profile is unavailable.");
        // Chrome can discard chrome:// URLs supplied by external launchers. First
        // rendezvous on an unguessable, content-free loopback page, then read the
        // profile on that exact target before disclosing the requested destination.
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var marker = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/#{Guid.NewGuid():N}");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var serving = ServeMarkerAsync(listener, lifetime.Token);
        try
        {
            await AttachMarkedTabAsync(file, marker, consent, cancellation,
                () => ChromeLauncher.LaunchVisible(profileName, marker.AbsoluteUri, localState, cancellation)).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            await serving.ConfigureAwait(false);
        }
        if (expected == null) return;
        await SendCdpAsync("Page.navigate", new { url = "chrome://version/" }, cancellation);
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(100, cancellation);
            string? path = await EvaluateStringAsync("location.href === 'chrome://version/' ? document.querySelector('#profile_path')?.textContent?.trim() : ''", cancellation);
            if (!string.IsNullOrEmpty(path))
            {
                if (string.Equals(path, Path.Combine(directory, expected), StringComparison.OrdinalIgnoreCase)) return;
                break;
            }
        }
        await CloseConnectionOnlyAsync();
        throw new RejectedRequest("Chrome did not confirm the requested profile. Navigation stopped.");
    }

    private static async Task ServeMarkerAsync(System.Net.Sockets.TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                using var stream = client.GetStream();
                try
                {
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                }
                catch (IOException) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task<Uri> BrowserEndpointAsync(ushort port, string path, CancellationToken cancellation)
    {
        // A previous session can leave a stale browser UUID. Discovery is restricted
        // to the same loopback port, and regular Chrome may disable HTTP discovery.
        static bool IsBrowserPath(string value) =>
            System.Text.RegularExpressions.Regex.IsMatch(value, @"^/devtools/browser(?:/[a-zA-Z0-9-]*)?$");
        if (!IsBrowserPath(path)) throw new RejectedRequest("Chrome supplied an invalid debugging endpoint.");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(2),
            MaxResponseContentBufferSize = 64 * 1024
        };
        try
        {
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/json/version", cancellation).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden)
                throw new RejectedRequest("Allow the remote debugging connection in Chrome and retry.");
            if (response.IsSuccessStatusCode)
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false));
                if (json.RootElement.TryGetProperty("webSocketDebuggerUrl", out var value) && value.ValueKind == JsonValueKind.String &&
                    Uri.TryCreate(value.GetString(), UriKind.Absolute, out var endpoint) && endpoint.Scheme == "ws" &&
                    endpoint.IsLoopback && endpoint.Port == port && IsBrowserPath(endpoint.AbsolutePath))
                    path = endpoint.AbsolutePath;
            }
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or JsonException) { }
        return new Uri($"ws://127.0.0.1:{port}{path}");
    }

    private async Task ConnectBrowserAsync(string file, CancellationToken token)
    {
        CommandCatalog.EnsureNoReparseSegments(file);
        var lines = (await File.ReadAllLinesAsync(file, token)).Select(l => l.Trim()).Where(l => l.Length != 0).ToArray();
        if (lines.Length < 2 || !ushort.TryParse(lines[0], out var port) || port == 0)
            throw new RejectedRequest("Invalid Chrome debugging port.");
        var endpoint = await BrowserEndpointAsync(port, lines[1], token).ConfigureAwait(false);
        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        lock (gate) cdpSocket = ws;
        await ws.ConnectAsync(endpoint, token);
    }

    internal async Task AttachMarkedTabAsync(string file, Uri marker, string consent, CancellationToken cancellation, Action? open = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        try
        {
            await ConnectBrowserAsync(file, token);
            open?.Invoke();
            for (int i = 0; i < 40; i++)
            {
                var targets = await SendCdpAsync("Target.getTargets", new { }, token);
                foreach (var tab in targets.GetProperty("targetInfos").EnumerateArray())
                {
                    if (tab.GetProperty("type").GetString() != "page" ||
                        !Uri.TryCreate(tab.GetProperty("url").GetString(), UriKind.Absolute, out var candidate) ||
                        candidate.Fragment != marker.Fragment || !MatchesDestination(marker, candidate)) continue;
                    string? targetId = tab.GetProperty("targetId").GetString();
                    var attached = await SendCdpAsync("Target.attachToTarget", new { targetId, flatten = true }, token);
                    targetSession = attached.GetProperty("sessionId").GetString();
                    return;
                }
                await Task.Delay(150, token);
            }
            throw new RejectedRequest("Could not identify the new Chrome tab. Check remote debugging and retry.");
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested &&
            ex is IOException or WebSocketException or OperationCanceledException)
        {
            throw new RejectedRequest(consent);
        }
        finally
        {
            if (targetSession == null) await CloseConnectionOnlyAsync().ConfigureAwait(false);
        }
    }

    private bool signedIn;
    public bool AttachSignedIn { get; set; }
    public string ConnectionLabel => signedIn ? "Connected to running Chrome" : "Dedicated Chrome automation window";
    private string? AutomationDirectory => userDataDir ?? temporaryProfile?.FullName;

    private static string RegularPort(string? state) => Path.Combine(state == null ?
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "User Data")
        : Path.GetDirectoryName(Path.GetFullPath(state))!, "DevToolsActivePort");

    private async Task<bool> TryConnectAsync(string file, CancellationToken cancellation)
    {
        if (!File.Exists(file)) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            await ConnectBrowserAsync(file, deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested && e is IOException or WebSocketException
            or OperationCanceledException or RejectedRequest or UnauthorizedAccessException)
        {
            cdpSocket?.Dispose();
            cdpSocket = null;
            return false;
        }
    }

    private async Task OpenFormTabAsync(Uri uri, string? profile, string? state, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(profile))
        {
            if (!AttachSignedIn || !File.Exists(RegularPort(state)))
                throw new RejectedRequest("To fill in your selected profile, enable the signed-in Chrome connection and remote debugging. No other profile was used.");
            await ConnectProfileTabAsync(profile, uri, state, ct);
            return;
        }
        if (AttachSignedIn && File.Exists(RegularPort(state)))
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await ConnectProfileTabAsync(profile, uri, state, deadline.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is RejectedRequest or WebSocketException
                or OperationCanceledException or IOException) { }
        }
        if (!signedIn && IsConnected && targetSession != null)
        {
            try { await SendCdpAsync("Runtime.evaluate", new { expression = "1" }, ct); return; }
            catch (Exception e) when (e is RejectedRequest or WebSocketException) { }
        }
        await CloseConnectionOnlyAsync();
        signedIn = false;
        string directory = userDataDir ?? (temporaryProfile = Directory.CreateTempSubdirectory("vendorsync-chrome-")).FullName;
        CommandCatalog.EnsureNoReparseSegments(directory);
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "DevToolsActivePort");
        if (!await TryConnectAsync(file, ct))
        {
            var chrome = ChromeLauncher.DiscoverChromeExecutable() ?? throw new RejectedRequest("Install Google Chrome to run Autopilot.");
            var start = new ProcessStartInfo(chrome) { UseShellExecute = false };
            foreach (var arg in new[] { "--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1",
                "--user-data-dir=" + directory, "--no-first-run", "--no-default-browser-check",
                "--disable-session-crashed-bubble", "--hide-crash-restore-bubble", "about:blank" })
                start.ArgumentList.Add(arg);
            chromeProcess = Process.Start(start) ?? throw new RejectedRequest("Could not start Chrome.");
            for (int i = 0; i < 100 && !await TryConnectAsync(file, ct); i++) await Task.Delay(120, ct);
            if (cdpSocket == null) throw new RejectedRequest("Chrome did not start its automation connection. Close the automation window and retry.");
        }
        var created = await SendCdpAsync("Target.createTarget", new { url = "about:blank" }, ct);
        await AttachPageAsync(created.GetProperty("targetId").GetString()!, ct);
    }

    private async Task AttachPageAsync(string targetId, CancellationToken ct)
    {
        var attached = await SendCdpAsync("Target.attachToTarget", new { targetId, flatten = true }, ct);
        targetSession = attached.GetProperty("sessionId").GetString();
    }

    public async Task<AutopilotPageInspection?> InspectActiveAsync(string? state, bool formsOnly, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        if (AttachSignedIn && File.Exists(RegularPort(state)))
        {
            if (!signedIn) { cdpSocket?.Dispose(); cdpSocket = null; targetSession = null; }
            if (signedIn && IsConnected || await TryConnectAsync(RegularPort(state), ct))
            {
                signedIn = true;
                var active = await FindVisibleAsync(formsOnly, deadline.Token);
                if (active != null) return active;
            }
        }
        if (signedIn) { cdpSocket?.Dispose(); cdpSocket = null; targetSession = null; signedIn = false; }
        if (cdpSocket?.State != WebSocketState.Open && (AutomationDirectory == null ||
            !await TryConnectAsync(Path.Combine(AutomationDirectory, "DevToolsActivePort"), ct))) return null;
        return await FindVisibleAsync(formsOnly, deadline.Token);
    }

    private async Task<AutopilotPageInspection?> FindVisibleAsync(bool formsOnly, CancellationToken ct)
    {
        if (targetSession != null)
        {
            var sessionId = targetSession;
            targetSession = null;
            try { await SendCdpAsync("Target.detachFromTarget", new { sessionId }, ct); }
            catch (RejectedRequest) { }
        }
        var result = await SendCdpAsync("Target.getTargets", new { }, ct);
        var matches = new List<(string Id, bool Focused)>();
        foreach (var page in result.GetProperty("targetInfos").EnumerateArray())
        {
            if (page.GetProperty("type").GetString() != "page") continue;
            try { BrowserAutomationService.ValidateBrowserUri(page.GetProperty("url").GetString()!); }
            catch (RejectedRequest) { continue; }
            string id = page.GetProperty("targetId").GetString()!;
            try
            {
                await AttachPageAsync(id, ct);
                var visibility = await EvaluateStringAsync("""
                    document.visibilityState !== 'visible' ? '' :
                    (document.hasFocus()?'focus':'visible') + (document.querySelector('form,textarea,[role=listitem] input,input:not([type=hidden]):not([type=search])')?' form':'')
                    """, ct);
                if (!string.IsNullOrEmpty(visibility) && (!formsOnly || visibility.EndsWith(" form", StringComparison.Ordinal)))
                    matches.Add((id, visibility.StartsWith("focus", StringComparison.Ordinal)));
            }
            catch (RejectedRequest) { }
            finally
            {
                var sessionId = targetSession;
                targetSession = null;
                if (sessionId != null) try { await SendCdpAsync("Target.detachFromTarget", new { sessionId }, ct); }
                    catch (RejectedRequest) { }
            }
        }
        if (matches.Count == 0) return null;
        if (matches.Count > 1 && matches.Count(m => m.Focused) != 1)
            throw new RejectedRequest("More than one Chrome window matches. Minimize the other windows or paste the intended link.");
        await AttachPageAsync(matches.OrderByDescending(m => m.Focused).First().Id, ct);
        var inspection = await InspectCurrentPageAsync(ct);
        BrowserAutomationService.ValidateBrowserUri(inspection.Url);
        return inspection;
    }

    internal async Task<string> ReadVisibleTextAsync(CancellationToken token)
    {
        await VerifyTabAsync(token);
        return await EvaluateStringAsync("""
            (() => {
                const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
                let text = '', count = 0;
                while (text.length < 900 && count++ < 2500 && walker.nextNode()) {
                    const node = walker.currentNode, el = node.parentElement;
                    if (!el || el.closest('input,textarea,select,[contenteditable],[aria-hidden=true],script,style,noscript')) continue;
                    const box = el.getBoundingClientRect();
                    if (box.width && box.height && box.bottom > 0 && box.top < innerHeight &&
                        box.right > 0 && box.left < innerWidth && getComputedStyle(el).visibility === 'visible')
                        text += ' ' + node.textContent.trim();
                }
                return text.trim().slice(0,900);
            })()
            """, token) ?? "";
    }

    private void EnsureActiveSession()
    {
        if (!IsConnected)
            throw new RejectedRequest("No active visible Chrome Autopilot tab is open. Open a URL first.");
    }

    private async Task<string?> EvaluateStringAsync(string expression, CancellationToken cancellation, bool awaitPromise = false)
    {
        var res = await SendCdpAsync("Runtime.evaluate", new
        {
            expression,
            returnByValue = true,
            awaitPromise
        }, cancellation).ConfigureAwait(false);

        if (res.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v))
        {
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => v.GetRawText()
            };
        }
        return null;
    }

    private async Task<JsonElement> SendCdpAsync(string method, object parameters, CancellationToken cancellation)
    {
        ClientWebSocket socket;
        lock (gate)
        {
            socket = cdpSocket ?? throw new RejectedRequest("Chrome CDP socket is disconnected.");
        }
        int id = Interlocked.Increment(ref nextMessageId);
        byte[] payload = targetSession == null
            ? JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters })
            : JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters, sessionId = targetSession });
        await socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellation).ConfigureAwait(false);

        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (!cancellation.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult recv;
            do
            {
                recv = await socket.ReceiveAsync(buffer, cancellation).ConfigureAwait(false);
                if (recv.MessageType == WebSocketMessageType.Close)
                    throw new RejectedRequest("Chrome CDP connection closed.");
                ms.Write(buffer, 0, recv.Count);
                if (ms.Length > 8 * 1024 * 1024)
                    throw new RejectedRequest("Chrome CDP response exceeded limit.");
            }
            while (!recv.EndOfMessage);

            using var doc = JsonDocument.Parse(ms.ToArray());
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var respId) && respId.TryGetInt32(out int rid) && rid == id)
            {
                if (root.TryGetProperty("error", out _))
                    throw new RejectedRequest($"Chrome CDP rejected '{method}'.", FailureKind.Execution);
                return root.TryGetProperty("result", out var result) ? result.Clone() : default;
            }
        }
        throw new OperationCanceledException(cancellation);
    }

    private async Task CloseConnectionOnlyAsync()
    {
        ClientWebSocket? ws;
        Process? proc;
        lock (gate)
        {
            ws = cdpSocket;
            cdpSocket = null;
            targetSession = null;
            proc = chromeProcess;
            chromeProcess = null;
        }
        if (ws != null)
        {
            try { ws.Abort(); ws.Dispose(); } catch { }
        }
        if (proc != null)
        {
            try
            {
                if (!Persistent && !proc.HasExited) { proc.Kill(entireProcessTree: true); proc.WaitForExit(3000); }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            proc.Dispose();
        }
        if (temporaryProfile is { } temp)
        {
            temporaryProfile = null;
            try { temp.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        await Task.CompletedTask;
    }

    public void Stop()
    {
        _ = CloseConnectionOnlyAsync();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
        }
        Stop();
    }
}
