using System.Collections.Generic;
using System.Collections.Specialized;
using System.Web;

namespace OpenDreamShared.Dream;

public static class ParamsHelpers {
    /// <summary>
    /// A global winset may separate its statements with spaces, as BYOND allows
    /// (".winset \"mainwindow.macro=hotkeymode hotkey_toggle.is-checked=true map.focus=true\"").
    /// Turns each space that starts a new "name=" statement, outside double quotes, into ';'.
    /// Spaces inside a value that are not followed by a new statement are left alone.
    /// </summary>
    public static string SeparateWinsetStatements(string winsetParams) {
        if (string.IsNullOrEmpty(winsetParams) || winsetParams.IndexOf(' ') < 0)
            return winsetParams;

        var result = new System.Text.StringBuilder(winsetParams.Length);
        var inQuotes = false;
        for (var i = 0; i < winsetParams.Length; i++) {
            var c = winsetParams[i];
            if (c == '\\' && inQuotes && i + 1 < winsetParams.Length) {
                result.Append(c).Append(winsetParams[++i]);
                continue;
            }

            if (c == '"') {
                inQuotes = !inQuotes;
            } else if (c == ' ' && !inQuotes && StartsStatement(winsetParams, i + 1)) {
                // Collapse the run of spaces into one separator
                while (i + 1 < winsetParams.Length && winsetParams[i + 1] == ' ')
                    i++;
                if (result.Length > 0 && result[^1] != ';' && result[^1] != '&')
                    result.Append(';');
                continue;
            }

            result.Append(c);
        }

        return result.ToString().TrimEnd(';');
    }

    /// <summary>Whether a "name=" (letters, digits, '.', '-', '_', ':') begins at <paramref name="start"/>.</summary>
    private static bool StartsStatement(string text, int start) {
        while (start < text.Length && text[start] == ' ')
            start++;

        var i = start;
        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '.' or '-' or '_' or ':'))
            i++;

        return i > start && i < text.Length && text[i] == '=';
    }

    /// <summary>
    /// Enumerates every key and value in a list2params string
    /// </summary>
    /// <returns>Each key in the list, and a <see cref="string"/> for a single value or <see cref="IEnumerable{string}"/> for multiple values</returns>
    /// <summary>
    /// The settings of a winset on one element ("style=\".a { x: 1; } .b { y: 2; }\";is-visible=true"). A value in
    /// double quotes is kept as written, ';' and '&' included, with \" and \\ unescaped; other values are URL-decoded
    /// as params are. Splitting on every ';' broke FS13's map stylesheet into pieces, and no maptext class applied.
    /// </summary>
    public static List<KeyValuePair<string, string>> SplitWinsetSettings(string winsetParams) {
        var settings = new List<KeyValuePair<string, string>>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;

        void Finish() {
            var setting = current.ToString();
            current.Clear();
            if (setting.Length == 0)
                return;

            var equals = setting.IndexOf('=');
            var key = HttpUtility.UrlDecode(equals < 0 ? setting : setting.Substring(0, equals)).Trim();
            var value = equals < 0 ? string.Empty : setting.Substring(equals + 1);
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') {
                var inner = new System.Text.StringBuilder(value.Length);
                for (var i = 1; i < value.Length - 1; i++) {
                    if (value[i] == '\\' && i + 1 < value.Length - 1 && value[i + 1] is '"' or '\\')
                        i++;
                    inner.Append(value[i]);
                }

                value = inner.ToString();
            } else {
                value = HttpUtility.UrlDecode(value);
            }

            if (key.Length > 0)
                settings.Add(new(key, value));
        }

        for (var i = 0; i < winsetParams.Length; i++) {
            var c = winsetParams[i];
            if (inQuotes && c == '\\' && i + 1 < winsetParams.Length) {
                current.Append(c).Append(winsetParams[++i]);
                continue;
            }

            if (c == '"')
                inQuotes = !inQuotes;
            else if (!inQuotes && c is ';' or '&') {
                Finish();
                continue;
            }

            current.Append(c);
        }

        Finish();
        return settings;
    }

    public static IEnumerable<KeyValuePair<string, object>> EnumerateParams2List(string queryString) {
        queryString = queryString.Replace(";", "&");
        NameValueCollection query = HttpUtility.ParseQueryString(queryString);

        foreach (string? queryKey in query.AllKeys) {
            string[]? queryValues = query.GetValues(queryKey);

            if (queryValues == null)
                continue;

            if (queryKey == null) { // queryValues contains every value without a key
                foreach (string value in queryValues.Distinct()) {
                    int count = queryValues.Count(item => item == value);

                    if (count > 1) { // "a;a;a" creates list(a=list("","",""))
                        yield return new(value, Enumerable.Repeat(string.Empty, count));
                    } else {
                        yield return new(value, string.Empty);
                    }
                }
            } else {
                yield return new(queryKey, queryValues.Length > 1 ? queryValues : queryValues[0]);
            }
        }
    }
}
