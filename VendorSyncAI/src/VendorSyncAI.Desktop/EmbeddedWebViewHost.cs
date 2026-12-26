using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using VendorSyncAI.Tools;

namespace VendorSyncAI.Desktop;

internal sealed record UserFieldEditEvent(string FieldId, string Label, string OldValue, string NewValue);

/// <summary>
/// Manages an embedded Microsoft.Web.WebView2 browser with a persistent isolated profile
/// under %LOCALAPPDATA%\VendorSyncAI\webview2\default\ and drives DOM inspection,
/// filling, readback verification, and PDF attachment via in-process DevTools Protocol.
/// Never auto-clicks Submit.
/// </summary>
internal sealed class EmbeddedWebViewHost : IDisposable
{
    private readonly SemaphoreSlim initGate = new(1, 1);
    private readonly WebView2 webView;
    private readonly string userDataDir;
    private readonly Dictionary<string, string> lastFilledValues = new(StringComparer.Ordinal);
    private bool initialized;
    private bool disposed;
    private bool suppressEditNotifications;

    public bool IsReady => initialized && !disposed && webView.CoreWebView2 != null;
    public string? RuntimeUnavailableReason { get; private set; }
    public string CurrentUrl { get; private set; } = "";
    public string CurrentTitle { get; private set; } = "";
    public bool CanGoBack => IsReady && webView.CanGoBack;
    public bool CanGoForward => IsReady && webView.CanGoForward;

    public event Action<string, string>? NavigationStateChanged;
    public event Action<UserFieldEditEvent>? FieldEditedByUser;
    public event Action? PageReadyForInspect;

    public EmbeddedWebViewHost(WebView2 control, string? profileDirectory = null)
    {
        webView = control ?? throw new ArgumentNullException(nameof(control));
        userDataDir = string.IsNullOrWhiteSpace(profileDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VendorSyncAI", "webview2", "default")
            : Path.GetFullPath(profileDirectory);
    }

    public async Task<bool> EnsureInitializedAsync()
    {
        if (disposed) return false;
        if (IsReady) return true;
        if (RuntimeUnavailableReason != null) return false;

        await initGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (disposed) return false;
            if (IsReady) return true;

            string version = "";
            try { version = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch { }
            if (string.IsNullOrWhiteSpace(version))
            {
                RuntimeUnavailableReason = "Microsoft Edge WebView2 Runtime is not installed. Use ↗ Open in Chrome instead.";
                return false;
            }

            Directory.CreateDirectory(userDataDir);
            var options = new CoreWebView2EnvironmentOptions("--disable-background-networking --no-first-run")
            {
                AreBrowserExtensionsEnabled = false
            };
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir, options).ConfigureAwait(true);
            await webView.EnsureCoreWebView2Async(env).ConfigureAwait(true);
            if (disposed || webView.CoreWebView2 == null) return false;

            var core = webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = true;
            core.Settings.IsWebMessageEnabled = true;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDefaultScriptDialogsEnabled = true;

            core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
            core.NewWindowRequested += (_, args) =>
            {
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
                {
                    args.Handled = true;
                    core.Navigate(u.AbsoluteUri);
                }
            };
            core.SourceChanged += (_, _) =>
            {
                CurrentUrl = core.Source ?? "";
                NavigationStateChanged?.Invoke(CurrentUrl, CurrentTitle);
            };
            core.DocumentTitleChanged += (_, _) =>
            {
                CurrentTitle = core.DocumentTitle ?? "";
                NavigationStateChanged?.Invoke(CurrentUrl, CurrentTitle);
            };
            core.NavigationCompleted += async (_, args) =>
            {
                CurrentUrl = core.Source ?? "";
                CurrentTitle = core.DocumentTitle ?? "";
                NavigationStateChanged?.Invoke(CurrentUrl, CurrentTitle);
                if (args.IsSuccess && !disposed)
                {
                    await InstallTeachByCorrectionListenerAsync().ConfigureAwait(true);
                    PageReadyForInspect?.Invoke();
                }
            };
            core.WebMessageReceived += OnWebMessageReceived;

            initialized = true;
            return true;
        }
        catch (Exception ex)
        {
            RuntimeUnavailableReason = $"WebView2 could not start ({ex.GetType().Name}). Use ↗ Open in Chrome instead.";
            return false;
        }
        finally
        {
            initGate.Release();
        }
    }

    public async Task<bool> NavigateAsync(string rawUrl)
    {
        if (disposed || string.IsNullOrWhiteSpace(rawUrl)) return false;
        string trimmed = rawUrl.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http" + (trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) ||
                                trimmed.StartsWith("127.0.0.1", StringComparison.OrdinalIgnoreCase) ? "://" : "s://") + trimmed;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;

        if (!await EnsureInitializedAsync().ConfigureAwait(true))
            return false;

        lastFilledValues.Clear();
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? _, CoreWebView2NavigationCompletedEventArgs args)
        {
            webView.CoreWebView2.NavigationCompleted -= Handler;
            tcs.TrySetResult(args.IsSuccess);
        }

        webView.CoreWebView2.NavigationCompleted += Handler;
        webView.CoreWebView2.Navigate(uri.AbsoluteUri);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var _ = cts.Token.Register(() =>
        {
            try { webView.CoreWebView2.NavigationCompleted -= Handler; } catch { }
            tcs.TrySetResult(false);
        });

        bool ok = await tcs.Task.ConfigureAwait(true);
        if (ok)
        {
            await WaitForFormReadyAsync(CancellationToken.None).ConfigureAwait(true);
            await InstallTeachByCorrectionListenerAsync().ConfigureAwait(true);
        }
        return ok;
    }

    public void GoBack() { if (CanGoBack) webView.GoBack(); }
    public void GoForward() { if (CanGoForward) webView.GoForward(); }
    public void Reload() { if (IsReady) { lastFilledValues.Clear(); webView.Reload(); } }

    public async Task<AutopilotPageInspection> InspectCurrentPageAsync(CancellationToken cancellation = default)
    {
        if (!IsReady)
            return new AutopilotPageInspection(CurrentUrl, CurrentTitle, false, false, []);

        string rawJson = await EvaluateStringAsync(ChromeFormAutopilot.BuildInspectFormScript(), cancellation).ConfigureAwait(true)
            ?? "{}";
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        string url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        string title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        bool isGoogleForm = root.TryGetProperty("isGoogleForm", out var gf) && gf.ValueKind == JsonValueKind.True;
        bool requiresSignIn = root.TryGetProperty("requiresSignIn", out var rs) && rs.ValueKind == JsonValueKind.True;

        var fields = new List<AutopilotFormField>();
        if (root.TryGetProperty("fields", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string id = item.TryGetProperty("fieldId", out var fid) ? fid.GetString() ?? "" : "";
                string label = item.TryGetProperty("label", out var lbl) ? lbl.GetString() ?? "" : "";
                string kind = item.TryGetProperty("kind", out var knd) ? knd.GetString() ?? "text" : "text";
                string val = item.TryGetProperty("currentValue", out var cv) ? cv.GetString() ?? "" : "";
                bool req = item.TryGetProperty("required", out var rp) && rp.ValueKind == JsonValueKind.True;
                string? accept = item.TryGetProperty("accept", out var ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() : null;
                var options = new List<string>();
                if (item.TryGetProperty("options", out var op) && op.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in op.EnumerateArray())
                        if (o.GetString() is { Length: > 0 } opt) options.Add(opt);
                }
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(label))
                    fields.Add(new AutopilotFormField(id, label, kind, val, req, options, accept));
            }
        }

        CurrentUrl = url;
        CurrentTitle = title;
        await InstallTeachByCorrectionListenerAsync().ConfigureAwait(true);
        return new AutopilotPageInspection(url, title, isGoogleForm, requiresSignIn, fields);
    }

    public async Task<AutopilotFillResult> FillFieldAsync(AutopilotFormField field, string value, CancellationToken cancellation = default)
    {
        if (!IsReady)
            return new AutopilotFillResult(field.FieldId, field.Label, value, false, "WebView2 not ready.");

        suppressEditNotifications = true;
        try
        {
            if (field.Kind == "file")
                return await FillFileInputAsync(field, value, cancellation).ConfigureAwait(true);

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

                  const highlight = (el) => {
                    try {
                      const prev = el.style.outline;
                      el.style.outline = '2px solid #4F46E5';
                      el.style.outlineOffset = '1px';
                      setTimeout(() => { try { el.style.outline = prev; } catch {} }, 1200);
                    } catch {}
                  };

                  window.__vsProgrammaticFill = true;
                  try {
                    if (kind === 'text' || kind === 'textarea' || kind === 'date') {
                      const input = target.matches('input,textarea') ? target : target.querySelector('input,textarea');
                      if (!input) return JSON.stringify({ ok: false, verified: false, msg: 'Input not found' });
                      if (input.disabled || input.readOnly || input.type === 'password')
                        return JSON.stringify({ ok: false, verified: false, msg: 'Not editable' });
                      if (readOnly)
                        return JSON.stringify({ ok: true, verified: input.isConnected && input.value === value && input.validity.valid && input.getAttribute('aria-invalid') !== 'true' });
                      highlight(input);
                      const proto = input.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                      const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                      if (setter) setter.call(input, value); else input.value = value;
                      input.dispatchEvent(new Event('input', { bubbles: true }));
                      input.dispatchEvent(new Event('change', { bubbles: true }));
                      return JSON.stringify({ ok: true, verified: String(input.value || '') === value, msg: String(input.value || '') === value ? 'Filled' : 'Value mismatch' });
                    }

                    if (kind === 'select') {
                      const sel = target.matches('select') ? target : target.querySelector('select');
                      if (!sel) return JSON.stringify({ ok: false, verified: false, msg: 'Select not found' });
                      const wanted = value.trim().toLowerCase();
                      let chosen = Array.from(sel.options).find(opt =>
                        (opt.value || '').trim().toLowerCase() === wanted || (opt.text || '').trim().toLowerCase() === wanted);
                      if (!chosen)
                        chosen = Array.from(sel.options).find(opt =>
                          (opt.text || '').toLowerCase().includes(wanted) || (opt.value || '').toLowerCase().includes(wanted));
                      if (!chosen) return JSON.stringify({ ok: false, verified: false, msg: 'Option not found' });
                      if (readOnly) return JSON.stringify({ ok: true, verified: sel.value === chosen.value && chosen.selected });
                      highlight(sel);
                      sel.value = chosen.value;
                      chosen.selected = true;
                      sel.dispatchEvent(new Event('input', { bubbles: true }));
                      sel.dispatchEvent(new Event('change', { bubbles: true }));
                      return JSON.stringify({ ok: true, verified: sel.value === chosen.value, msg: 'Selected ' + chosen.text });
                    }

                    return JSON.stringify({ ok: false, verified: false, msg: 'Unsupported kind: ' + kind });
                  } finally {
                    window.__vsProgrammaticFill = false;
                  }
                })
                """;

            string raw = await EvaluateStringAsync(script + "(false)", cancellation).ConfigureAwait(true)
                ?? "{\"ok\":false,\"verified\":false,\"msg\":\"No response\"}";
            using var doc = JsonDocument.Parse(raw);
            bool ok = doc.RootElement.TryGetProperty("ok", out var op) && op.GetBoolean();
            bool verified = doc.RootElement.TryGetProperty("verified", out var vp) && vp.GetBoolean();
            string msg = doc.RootElement.TryGetProperty("msg", out var mp) ? mp.GetString() ?? "" : "";

            if (ok)
            {
                await Task.Delay(80, cancellation).ConfigureAwait(true);
                using var check = JsonDocument.Parse(await EvaluateStringAsync(script + "(true)", cancellation).ConfigureAwait(true) ?? "{}");
                verified = check.RootElement.TryGetProperty("verified", out var flag) && flag.GetBoolean();
                msg = verified ? "Verified in WebView2 DOM" : "DOM readback mismatch";
            }
            if (verified)
                lastFilledValues[field.FieldId] = value ?? "";
            return new AutopilotFillResult(field.FieldId, field.Label, value ?? "", ok && verified, msg);
        }
        finally
        {
            suppressEditNotifications = false;
        }
    }

    public async Task ClearFormValuesAsync(CancellationToken cancellation = default)
    {
        if (!IsReady) return;
        suppressEditNotifications = true;
        lastFilledValues.Clear();
        try
        {
            await EvaluateStringAsync("""
                (() => {
                  window.__vsProgrammaticFill = true;
                  try {
                    document.querySelectorAll('input, textarea, select').forEach(el => {
                      const tag = el.tagName.toLowerCase();
                      const type = (el.type || 'text').toLowerCase();
                      if (['submit','button','hidden','reset','image'].includes(type)) return;
                      if (tag === 'select') el.selectedIndex = 0;
                      else if (type === 'checkbox' || type === 'radio') el.checked = false;
                      else if (type === 'file') el.value = '';
                      else {
                        const proto = tag === 'textarea' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                        const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
                        if (setter) setter.call(el, ''); else el.value = '';
                      }
                      el.dispatchEvent(new Event('input', { bubbles: true }));
                      el.dispatchEvent(new Event('change', { bubbles: true }));
                    });
                    return 'cleared';
                  } finally { window.__vsProgrammaticFill = false; }
                })()
                """, cancellation).ConfigureAwait(true);
        }
        finally
        {
            suppressEditNotifications = false;
        }
    }

    private async Task<AutopilotFillResult> FillFileInputAsync(AutopilotFormField field, string filePath, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new AutopilotFillResult(field.FieldId, field.Label, filePath, false, "File does not exist.");

        string fullPath = Path.GetFullPath(filePath);
        if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            return new AutopilotFillResult(field.FieldId, field.Label, filePath, false, "Reparse point files are not allowed.");

        var core = webView.CoreWebView2;
        string docRaw = await core.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{\"depth\":1}").ConfigureAwait(true);
        using var docJson = JsonDocument.Parse(docRaw);
        int rootId = docJson.RootElement.GetProperty("root").GetProperty("nodeId").GetInt32();

        string queryParams = JsonSerializer.Serialize(new
        {
            nodeId = rootId,
            selector = $"[data-vendorsyncai-qid=\"{field.FieldId}\"]"
        });
        string queryRaw = await core.CallDevToolsProtocolMethodAsync("DOM.querySelector", queryParams).ConfigureAwait(true);
        using var queryJson = JsonDocument.Parse(queryRaw);
        int nodeId = queryJson.RootElement.TryGetProperty("nodeId", out var nid) ? nid.GetInt32() : 0;
        if (nodeId <= 0)
            return new AutopilotFillResult(field.FieldId, field.Label, fullPath, false, "File input node not found.");

        string setParams = JsonSerializer.Serialize(new { nodeId, files = new[] { fullPath } });
        await core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", setParams).ConfigureAwait(true);

        long expectedLen = new FileInfo(fullPath).Length;
        string result = await EvaluateStringAsync($$"""
            (() => {
              const input = document.querySelector('[data-vendorsyncai-qid="' + {{JsonSerializer.Serialize(field.FieldId)}} + '"]');
              const file = input?.files?.[0];
              return file?.name === {{JsonSerializer.Serialize(Path.GetFileName(fullPath))}} && file.size === {{expectedLen}} ? 'match' : 'mismatch';
            })()
            """, cancellation).ConfigureAwait(true) ?? "mismatch";
        bool verified = result == "match";
        return new AutopilotFillResult(field.FieldId, field.Label, Path.GetFileName(fullPath), verified,
            verified ? "Verified PDF attachment in WebView2" : "Could not verify PDF attachment");
    }

    private async Task InstallTeachByCorrectionListenerAsync()
    {
        if (!IsReady) return;
        try
        {
            await EvaluateStringAsync("""
                (() => {
                  if (window.__vsTeachHooked) return 'already';
                  window.__vsTeachHooked = true;
                  const getLabel = (el) => {
                    if (el.id) {
                      const lbl = document.querySelector('label[for="' + CSS.escape(el.id) + '"]');
                      if (lbl) return lbl.innerText.trim();
                    }
                    const p = el.closest('label');
                    if (p) return p.innerText.trim();
                    return el.getAttribute('aria-label') || el.getAttribute('placeholder') || el.getAttribute('name') || '';
                  };
                  const notify = (el) => {
                    if (window.__vsProgrammaticFill) return;
                    if (!el || !el.matches('input:not([type="file"]):not([type="password"]), textarea, select')) return;
                    const qid = el.getAttribute('data-vendorsyncai-qid') || '';
                    if (!qid) return;
                    const value = el.tagName === 'SELECT'
                      ? (el.options[el.selectedIndex]?.text || el.value || '')
                      : String(el.value || '');
                    try {
                      window.chrome.webview.postMessage(JSON.stringify({
                        type: 'vendorsync_field_edit',
                        fieldId: qid,
                        label: getLabel(el),
                        value
                      }));
                    } catch {}
                  };
                  document.addEventListener('change', (e) => notify(e.target), true);
                  document.addEventListener('blur', (e) => notify(e.target), true);
                  return 'hooked';
                })()
                """, CancellationToken.None).ConfigureAwait(true);
        }
        catch { }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (suppressEditNotifications || disposed) return;
        try
        {
            string raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(raw) || raw[0] != '{') return;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var t) || t.GetString() != "vendorsync_field_edit") return;
            string fieldId = root.TryGetProperty("fieldId", out var fid) ? fid.GetString() ?? "" : "";
            string label = root.TryGetProperty("label", out var lbl) ? lbl.GetString() ?? "" : "";
            string newVal = root.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(fieldId)) return;

            lastFilledValues.TryGetValue(fieldId, out string? oldVal);
            oldVal ??= "";
            if (string.Equals(oldVal, newVal, StringComparison.Ordinal)) return;

            lastFilledValues[fieldId] = newVal;
            FieldEditedByUser?.Invoke(new UserFieldEditEvent(fieldId, label, oldVal, newVal));
        }
        catch { }
    }

    private async Task WaitForFormReadyAsync(CancellationToken cancellation)
    {
        for (int i = 0; i < 25; i++)
        {
            string? ready = await EvaluateStringAsync(
                "document.readyState + '|' + document.querySelectorAll('input,textarea,select').length",
                cancellation).ConfigureAwait(true);
            if (ready != null && ready.StartsWith("complete|", StringComparison.Ordinal) &&
                int.TryParse(ready["complete|".Length..], out int count) && count > 0)
                return;
            await Task.Delay(120, cancellation).ConfigureAwait(true);
        }
    }

    private async Task<string?> EvaluateStringAsync(string expression, CancellationToken cancellation)
    {
        if (!IsReady) return null;
        cancellation.ThrowIfCancellationRequested();
        string paramsJson = JsonSerializer.Serialize(new
        {
            expression,
            returnByValue = true,
            awaitPromise = false
        });
        string raw = await webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate", paramsJson).ConfigureAwait(true);
        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty("result", out var result)) return null;
        if (!result.TryGetProperty("value", out var val)) return null;
        return val.ValueKind == JsonValueKind.String ? val.GetString() : val.ToString();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (webView.CoreWebView2 != null)
                webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            webView.Dispose();
        }
        catch { }
        initGate.Dispose();
    }
}
