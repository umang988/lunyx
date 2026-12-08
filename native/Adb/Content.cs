namespace Lunyx.Android;

// Android's content providers (the media index, messages, calls, contacts) through "content query", which
// prints each row as "Row: <n> col=value, col=value, …": the columns in the order asked for, NULL for none.
static class Content
{
    // The rows of a query, each the columns asked for in that order (null for NULL). An empty list when there
    // are none. what names the list for the message when the phone refuses ("its photos").
    public static async Task<List<string[]>> Query(string serial, string uri, string[] cols, string what,
        string where = null, string sort = null, int timeoutMs = 120000)
    {
        var cmd = $"content query --uri {Adb.Quote(uri)} --projection {string.Join(':', cols)}"
            + (where != null ? " --where " + Adb.Quote(where) : "")
            + (sort != null ? " --sort " + Adb.Quote(sort) : "");
        var r = await Adb.Shell(serial, cmd, timeoutMs: timeoutMs);
        if (!r.Out.Contains("Row: 0 ", StringComparison.Ordinal))
        {
            if (r.Text.Length == 0 || r.Out.Contains("No result found", StringComparison.Ordinal)) return new();
            throw new AdbException($"The phone did not list {what}: {r.Text.Split('\n')[0].Trim()}");
        }
        return Rows(r.Out, cols).ToList();
    }

    // A value may itself hold ", " and line breaks (a message can hold anything), so a value ends where
    // ", <next column>=" begins, and a row where "\nRow: <next number> <first column>=" does: the rows are
    // numbered from 0 in order, which a message's text will not happen to repeat. Free text is best asked
    // for last, where nothing but the row's end can stop it early.
    public static IEnumerable<string[]> Rows(string text, string[] cols)
    {
        int n = 0;
        int at = text.IndexOf($"Row: 0 {cols[0]}=", StringComparison.Ordinal);
        while (at >= 0)
        {
            int next = text.IndexOf($"\nRow: {n + 1} {cols[0]}=", at + 5, StringComparison.Ordinal);
            int end = next < 0 ? text.Length : next;
            var v = new string[cols.Length];
            int p = at + $"Row: {n} ".Length;
            bool ok = true;
            for (int c = 0; c < cols.Length; c++)
            {
                var key = cols[c] + "=";
                if (p + key.Length > end || string.CompareOrdinal(text, p, key, 0, key.Length) != 0) { ok = false; break; }
                p += key.Length;
                int stop = c + 1 < cols.Length ? text.IndexOf(", " + cols[c + 1] + "=", p, end - p, StringComparison.Ordinal) : end;
                if (stop < 0) { ok = false; break; }
                var s = c + 1 < cols.Length ? text[p..stop] : text[p..stop].TrimEnd('\r', '\n');
                v[c] = s == "NULL" ? null : s;
                p = stop + 2;
            }
            if (ok) yield return v;
            n++;
            at = next < 0 ? -1 : next + 1;
        }
    }

    public static long Long(string s) => long.TryParse(s, out var x) ? x : 0;
}
