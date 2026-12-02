using System.IO;
using System.Net;
using System.Text;
using System.Web;
using OpenDreamShared.Interface.Descriptors;
using OpenDreamClient.Resources;
using OpenDreamShared.Network.Messages;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.WebView;
using Robust.Shared.Console;
using Robust.Shared.ContentPack;
using Robust.Shared.Network;
using Robust.Shared.Utility;

namespace OpenDreamClient.Interface.Controls;

internal sealed partial class ControlBrowser : InterfaceControl {
    private static readonly Dictionary<string, string> FileExtensionMimeTypes = new() {
        { "css", "text/css" },
        { "html", "text/html" },
        { "htm", "text/html" },
        { "png", "image/png" },
        { "svg", "image/svg+xml" },
        { "jpeg", "image/jpeg" },
        { "jpg", "image/jpeg" },
        { "js", "application/javascript" },
        { "json", "application/json" },
        { "ttf", "font/ttf" },
        { "txt", "text/plain" }
    };

    [Dependency] private IResourceManager _resourceManager = default!;
    [Dependency] private IClientNetManager _netManager = default!;
    [Dependency] private IDreamResourceManager _dreamResource = default!;

    private readonly ISawmill _sawmill = Logger.GetSawmill("opendream.browser");

    private PanelContainer _panel = default!;
    private WebViewControl _webView = default!;

    /// <summary>For the interface self-test: runs a script in this control's page.</summary>
    public void SelfTestRunScript(string script) {
        _webView.ExecuteJavaScript(script);
    }

    public ControlBrowser(ControlDescriptor controlDescriptor, ControlWindow window)
        : base(controlDescriptor, window) {
        IoCManager.InjectDependencies(this);
    }

    protected override Control CreateUIElement() {
        _panel = new PanelContainer {
            Children = {
                (_webView = new WebViewControl {AlwaysActive = true})
            }
        };

        _webView.AddResourceRequestHandler(RequestHandler);
        _webView.AddBeforeBrowseHandler(BeforeBrowseHandler);
        _webView.OnVisibilityChanged += (args) => {
            if (args.Visible) {
                OnShowEvent();
            } else {
                OnHideEvent();
            }
        };

        if(ControlDescriptor.IsVisible.Value)
            OnShowEvent();
        else
            OnHideEvent();

        return _panel;
    }

    // The keyboard goes to the page itself (tgui say winsets tgui_say.browser.focus=true when it opens)
    protected override bool HasFocus() => _webView.HasKeyboardFocus();

    protected override void GrabFocus() => _webView.GrabKeyboardFocus();

    protected override void UpdateElementDescriptor() {
        base.UpdateElementDescriptor();

        // The skin's background-color, as BYOND paints a browser control before and around its page; white
        // only when the skin sets none.
        _panel.PanelOverride = new StyleBoxFlat(ControlDescriptor.BackgroundColor.Value != Color.Transparent
            ? ControlDescriptor.BackgroundColor.Value
            : Color.White);
    }

    public override void Output(string value, string? jsFunction) {
        if (jsFunction == null) return;

        // Prepare the argument to be used in JS
        //output is formatted by list2params sometimes, which means raw strings are url encoded, but the message contains & chars which are not encoded that are the params
        //so we split on &, url decode the parts, and then join them back together with , as the separator for the JS params
        var parts = value.Split('&');
        for (var i = 0; i < parts.Length; i++) {
            parts[i] = "\""+HttpUtility.JavaScriptStringEncode(HttpUtility.UrlDecode(parts[i]))+"\""; //wrap in quotes and encode for JS
        }

        // Insert the values directly into JS and execute it (what could go wrong??)
        _webView.ExecuteJavaScript($"{jsFunction}({string.Join(",", parts)})");
    }

    public void SetFileSource(ResPath? filepath) {
        if (filepath != null) {
            // hostname must be the localhost IP for TGUI to work properly
            _webView.Url = "http://127.0.0.1/" + filepath;
        } else {
            _webView.Url = "about:blank";
        }
    }

    private void BeforeBrowseHandler(IBeforeBrowseContext context) {
        // An exception in here will freeze up / crash CEF, so catch any
        try {
            if (string.IsNullOrEmpty(_webView.Url))
                return;

            Uri oldUri = new Uri(_webView.Url);
            Uri newUri = new Uri(context.Url);

            if (newUri.Scheme == "byond" || (newUri.AbsolutePath == oldUri.AbsolutePath && newUri.Query != string.Empty)) {
                context.DoCancel();

                switch (newUri.Host) {
                    case "winset":
                        HandleEmbeddedWinset(newUri.Query);
                        return;
                    case "winget":
                        HandleEmbeddedWinget(newUri.Query);
                        return;
                    default: {
                        var msg = new MsgTopic { Query = newUri.Query };
                        _netManager.ClientSendMessage(msg);
                        break;
                    }
                }
            }
        } catch (Exception e) {
            _sawmill.Error($"Exception in BeforeBrowseHandler: {e}");
        }
    }

    private void RequestHandler(IRequestHandlerContext context) {
        // An exception in here will crash RT (and not log it because it's uncaught)
        try {
            Uri newUri = new Uri(context.Url);

            if (newUri is {Scheme: "http", Host: "127.0.0.1"}) {
                Stream stream;
                HttpStatusCode status;
                var resource = new ResPath(newUri.AbsolutePath);
                var path = HttpUtility.UrlDecode(resource.CanonPath); // files are saved in decoded form

                if (!_dreamResource.EnsureCacheFile(path)) {
                    stream = Stream.Null;
                    status = HttpStatusCode.NotFound;
                } else {
                    try {
                        stream = _resourceManager.UserData.OpenRead(
                            _dreamResource.GetCacheFilePath(path));
                        status = HttpStatusCode.OK;
                    } catch (FileNotFoundException) {
                        stream = Stream.Null;
                        status = HttpStatusCode.NotFound;
                    } catch (Exception e) {
                        _sawmill.Error($"Exception while loading file from {path}:\n{e}");
                        stream = Stream.Null;
                        status = HttpStatusCode.InternalServerError;
                    }
                }

                var mimeType = FileExtensionMimeTypes.GetValueOrDefault(resource.Extension, "application/octet-stream");
                context.DoRespondStream(stream, mimeType, status);
            }
        } catch (Exception e) {
            _sawmill.Error($"Exception in RequestHandler: {e}");
            context.DoCancel();
        }
    }

    /// <summary>
    /// BYOND 516's page storage: window.hubStorage, window.domainStorage and window.serverStorage, kept between
    /// sessions (here in the embedded browser's localStorage, one prefix each), announced to the page with the
    /// "byondstorageupdated" event it waits for.
    /// </summary>
    private const string ByondStorageScript = @"(function () {
  if (!window.hubStorage || !window.hubStorage.getItem) {
    var make = function (prefix) {
      var keys = function () {
        var found = [];
        for (var i = 0; i < window.localStorage.length; i++) {
          var key = window.localStorage.key(i);
          if (key && key.indexOf(prefix) === 0) found.push(key);
        }
        return found;
      };
      return {
        getItem: function (key) { return window.localStorage.getItem(prefix + key); },
        setItem: function (key, value) { window.localStorage.setItem(prefix + key, String(value)); },
        removeItem: function (key) { window.localStorage.removeItem(prefix + key); },
        clear: function () { keys().forEach(function (key) { window.localStorage.removeItem(key); }); },
        key: function (index) { var all = keys(); return index < all.length ? all[index].substring(prefix.length) : null; },
        get length() { return keys().length; }
      };
    };
    try {
      window.hubStorage = make('byond.hub.');
      window.domainStorage = make('byond.domain.');
      window.serverStorage = make('byond.server.');
    } catch (e) {
      return;
    }
  }
  document.dispatchEvent(new Event('byondstorageupdated'));
})();";

    /// <summary>
    /// Applies a browser-options value ("+byondstorage", "-byondstorage", "+find,refresh,devtools"). Only the page
    /// storage does anything here; the browser's own find, refresh and devtools options are accepted.
    /// </summary>
    public void ApplyBrowserOptions(string options) {
        foreach (var option in options.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            // A '+' in a URL query arrives as a space
            var name = option.TrimStart('+', ' ');
            if (name.Equals("byondstorage", StringComparison.OrdinalIgnoreCase) && !option.StartsWith('-'))
                _webView.ExecuteJavaScript(ByondStorageScript);
        }
    }

    /// <summary>
    /// Handles an embedded winset
    /// <code>byond://winset?command=.quit</code>
    /// </summary>
    /// <param name="query">The query portion of the embedded winset</param>
    private void HandleEmbeddedWinset(string query) {
        // Strip the question mark out before parsing
        // Also replace ';' with '&' because they're both usable here
        var queryParams = HttpUtility.ParseQueryString(query.Substring(1).Replace(';', '&'));

        // We need to extract the control element (if one was included)
        string? element = queryParams.Get("element");
        queryParams.Remove("element");

        // browser-options is about this page's own browser (BYOND 516): "+byondstorage" asks for the page storage
        if (queryParams.Get("browser-options") is { } browserOptions) {
            queryParams.Remove("browser-options");
            ApplyBrowserOptions(browserOptions);

            // Byond.winset(null, 'browser-options', ...) sends an empty id with it; nothing else is left to set
            if (string.IsNullOrEmpty(queryParams.Get("id")))
                queryParams.Remove("id");
            if (queryParams.AllKeys.Length == 0) // (not .Count: the content sandbox does not allow it)
                return;
        }

        // Wrap each parameter in quotes so the entire value is used.
        // Not "id": it names the element the other parameters apply to (BYOND's byond://winset?id=x&...),
        // and WinSet() looks it up as given, so a quoted id matched no element and the whole winset was
        // dropped (every tgui Byond.winset(Byond.windowId, ...): showing, moving, resizing, closing).
        foreach (var paramKey in queryParams.AllKeys) {
            var paramValue = queryParams[paramKey];
            if (paramValue == null || paramKey == "id")
                continue;

            queryParams.Set(paramKey, $"\"{paramValue}\"");
        }

        // Reassemble the query params without element then convert to winset syntax
        var modifiedQuery = queryParams.ToString();
        modifiedQuery = HttpUtility.UrlDecode(modifiedQuery);
        modifiedQuery = modifiedQuery!.Replace('&', ';'); // TODO: More robust parsing

        // We can finally call winset
        _sawmill.Debug($"page {ControlDescriptor.Id.AsRaw()} winset {element}: {modifiedQuery}");
        InterfaceManager.WinSet(element, modifiedQuery);
    }

    /// <summary>
    /// Handles an embedded winget
    /// </summary>
    /// <param name="query">The query portion of the embedded winget</param>
    // Example: byond://winget?id=browseroutput&property=size&callback=JSFunction
    // (Not in the XML comment because '&' breaks that apparently)
    private void HandleEmbeddedWinget(string query) {
        // Strip the question mark out before parsing
        // Also replace ';' with '&' because they're both usable here
        var queryParams = HttpUtility.ParseQueryString(query.Substring(1).Replace(';', '&'));

        var elementId = queryParams.Get("id");
        var property = queryParams.Get("property");
        var callback = queryParams.Get("callback");
        if (elementId == null || property == null || callback == null) {
            _sawmill.Error($"Required arg 'id', 'property', or 'callback' not provided in embedded winget ({query})");
            return;
        }

        // TG uses property=* but really just wants size
        // TODO: Actual winget * support
        bool forceJson = true;
        if (property == "*") {
            property = "size";
            forceJson = false; // property=* does not return "as json" values (why?!)
        }

        // Multiple properties can be queried in a single winget with "&property=size,view-size"
        var properties = property.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var jsonBuilder = new StringBuilder(); // Build the JSON object that the callback receives

        jsonBuilder.Append("{ ");
        foreach (var wingetting in properties) {
            if (jsonBuilder.Length > 2)
                jsonBuilder.Append(", ");

            jsonBuilder.Append('"');
            jsonBuilder.Append(HttpUtility.JavaScriptStringEncode(wingetting));
            jsonBuilder.Append("\": ");

            var result = InterfaceManager.WinGet(elementId, wingetting, forceJson: forceJson);
            if (forceJson) {
                jsonBuilder.Append(result);
            } else {
                jsonBuilder.Append('"');
                jsonBuilder.Append(HttpUtility.JavaScriptStringEncode(result));
                jsonBuilder.Append('"');
            }
        }

        jsonBuilder.Append(" }");

        // Execute the callback
        var json = jsonBuilder.ToString();
        _sawmill.Debug($"page {ControlDescriptor.Id.AsRaw()} winget {elementId} {property}: {json}");
        _webView.ExecuteJavaScript($"{callback}({json})");
    }

    private void OnShowEvent() {
        ControlDescriptorBrowser controlDescriptor = (ControlDescriptorBrowser)ControlDescriptor;
        if (!string.IsNullOrWhiteSpace(controlDescriptor.OnShowCommand.Value)) {
            InterfaceManager.RunCommand(controlDescriptor.OnShowCommand.AsRaw());
        }
    }

    private void OnHideEvent() {
        ControlDescriptorBrowser controlDescriptor = (ControlDescriptorBrowser)ControlDescriptor;
        if (!string.IsNullOrWhiteSpace(controlDescriptor.OnHideCommand.Value)) {
            InterfaceManager.RunCommand(controlDescriptor.OnHideCommand.AsRaw());
        }
    }
}

public sealed class BrowseWinCommand : IConsoleCommand {
    public string Command => "browsewin";
    public string Description => "";
    public string Help => "";

    public void Execute(IConsoleShell shell, string argStr, string[] args) {
        if (args.Length != 1) {
            shell.WriteError("Incorrect amount of arguments! Must be a single one.");
            return;
        }

        var parameters = new BrowserWindowCreateParameters(1280, 720) {Url = args[0]};

        var cef = IoCManager.Resolve<IWebViewManager>();
        cef.CreateBrowserWindow(parameters);
    }
}
