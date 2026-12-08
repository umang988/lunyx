using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Lunyx.Android;
using Lunyx.Core;

namespace Lunyx.Api;

// Texts, calls and contacts, read from Android's own providers with "content query" (Content.cs). Over adb a
// phone lets these be read but not changed, and not sent: replying and calling hand over to the phone's own
// Messages and Phone apps, with the number and the text filled in. Chats that Google Messages keeps to itself
// (RCS chats with people) are not in these providers; business messages (RCS cards) are, as MMS.
static class MessagesApi
{
    static readonly string[] SmsCols = { "_id", "thread_id", "date", "type", "read", "address", "body" };
    static readonly string[] MmsCols = { "_id", "thread_id", "date", "msg_box", "read" };
    static readonly string[] PartCols = { "_id", "mid", "ct", "text" };
    static readonly string[] ThreadCols = { "_id", "read", "recipient_ids" };
    static readonly string[] CanonCols = { "_id", "address" };
    static readonly string[] CallCols = { "_id", "date", "duration", "type", "number", "name", "geocoded_location" };
    static readonly string[] PeopleCols = { "contact_id", "starred", "mimetype", "data2", "data3", "data4", "data5", "data6", "display_name", "data1" };
    const string Threads = "content://mms-sms/conversations?simple=true", Canon = "content://mms-sms/canonical-addresses";
    const string MimeName = "vnd.android.cursor.item/name", MimePhone = "vnd.android.cursor.item/phone_v2", MimeEmail = "vnd.android.cursor.item/email_v2",
        MimeOrg = "vnd.android.cursor.item/organization", MimePostal = "vnd.android.cursor.item/postal-address_v2", MimeNote = "vnd.android.cursor.item/note",
        MimeEvent = "vnd.android.cursor.item/contact_event", MimeWeb = "vnd.android.cursor.item/website", MimeNick = "vnd.android.cursor.item/nickname";

    // By phone serial: the addresses Android files conversations under, by their id (they never change).
    static readonly ConcurrentDictionary<string, ConcurrentDictionary<long, string>> canon = new();
    // Pictures and cards from MMS, two at a time ("content read" starts a Java process on the phone).
    static readonly Lifo parts = new(2, 60);

    public static void Register()
    {
        // { msgs: [{ id, mms, thread, date (ms), box (1 in, 2 sent, 3 draft, 4 outbox, 5 failed, 6 queued), read,
        //   from, text, parts: [{ id, type }] }], threads: [{ id, read, addrs }], max: { sms, mms } }, newest first.
        // With since ({ sms, mms }: the highest ids the page has), only the messages after those; threads always.
        Api.On("msgs.list", a => Task.Run<object>(async () =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var s = link.Serial;
            long sinceSms = -1, sinceMms = -1;
            if (a["since"] is System.Text.Json.Nodes.JsonObject since)
            {
                sinceSms = (long)Args.Number(since["sms"]);
                sinceMms = (long)Args.Number(since["mms"]);
                if (sinceSms < 0 || sinceMms < 0) sinceSms = sinceMms = -1;
            }
            var sms = Content.Query(s, "content://sms", SmsCols, "its texts", sinceSms >= 0 ? $"_id>{sinceSms}" : null);
            var mms = Content.Query(s, "content://mms", MmsCols, "its MMS", sinceMms >= 0 ? $"_id>{sinceMms}" : null);
            var part = Content.Query(s, "content://mms/part", PartCols, "its MMS", sinceMms >= 0 ? $"mid>{sinceMms} AND ct<>'application/smil'" : "ct<>'application/smil'");
            var threads = Content.Query(s, Threads, ThreadCols, "its conversations");
            await Task.WhenAll(sms, mms, part, threads);

            var msgs = new List<Msg>(sms.Result.Count + mms.Result.Count);
            long maxSms = Math.Max(sinceSms, 0), maxMms = Math.Max(sinceMms, 0);
            foreach (var v in sms.Result)
            {
                var m = new Msg { id = Content.Long(v[0]), thread = Content.Long(v[1]), date = Content.Long(v[2]), box = (int)Content.Long(v[3]), read = v[4] != "0", from = v[5], text = v[6] ?? "" };
                if (m.id <= 0) continue;
                maxSms = Math.Max(maxSms, m.id);
                msgs.Add(m);
            }
            var byMms = new Dictionary<long, Msg>();
            foreach (var v in mms.Result)
            {
                var m = new Msg { id = Content.Long(v[0]), mms = true, thread = Content.Long(v[1]), date = Content.Long(v[2]) * 1000, box = (int)Content.Long(v[3]), read = v[4] != "0", text = "" };
                if (m.id <= 0) continue;
                maxMms = Math.Max(maxMms, m.id);
                msgs.Add(m);
                byMms[m.id] = m;
            }
            foreach (var v in part.Result.OrderBy(v => Content.Long(v[0])))
            {
                if (!byMms.TryGetValue(Content.Long(v[1]), out var m) || v[2] == null) continue;
                if (v[2] == "text/plain") m.text = m.text.Length == 0 ? v[3] ?? "" : m.text + "\n" + v[3];
                else (m.parts ??= new()).Add(new Piece { id = Content.Long(v[0]), type = v[2] });
            }

            var known = canon.GetOrAdd(s, _ => new());
            var list = threads.Result.Select(v => (id: Content.Long(v[0]), read: v[1] != "0",
                ids: (v[2] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Content.Long).Where(x => x > 0).ToArray())).ToList();
            var missing = list.SelectMany(t => t.ids).Where(x => !known.ContainsKey(x)).Distinct().ToList();
            if (missing.Count > 0)
                foreach (var v in await Content.Query(s, Canon, CanonCols, "its conversations", missing.Count > 40 ? null : $"_id IN ({string.Join(',', missing)})"))
                {
                    long cid = Content.Long(v[0]);
                    if (cid > 0 && v[1] != null) known[cid] = v[1];
                }
            return new
            {
                msgs = msgs.OrderByDescending(m => m.date),
                threads = list.Select(t => new { t.id, t.read, addrs = t.ids.Select(x => known.TryGetValue(x, out var ad) ? ad : null).Where(x => x != null) }),
                max = new { sms = maxSms, mms = maxMms },
            };
        }));

        // A business card's JSON, or an MMS part's text, by part id.
        Api.On("msgs.part", async a =>
        {
            var b = await Part(a.Str("phone"), (long)a.Num("id"));
            return b == null ? null : Encoding.UTF8.GetString(b);
        });

        // Opens the phone's Messages app at a new text to these numbers, with the text typed in. The phone sends it
        // when Send is tapped there.
        Api.On("msgs.compose", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var to = a.Arr("to").Select(n => Number(Args.String(n))).Distinct().ToList();
            if (to.Count == 0) throw new Bad("Who to? Type a phone number.");
            var body = a.Str("body") ?? "";
            if (body.Length > 5000) throw new Bad("That text is too long.");
            var r = await Adb.Shell(link.Serial, "am start -a android.intent.action.SENDTO -d " + Adb.Quote("smsto:" + string.Join(';', to))
                + (body.Length > 0 ? " --es sms_body " + Adb.Quote(body) : ""));
            if (r.Text.Contains("Error", StringComparison.Ordinal)) throw new Bad("The phone has no app to send texts with.");
            return true;
        });

        // { id, date (ms), dur (s), type (1 in, 2 out, 3 missed, 4 voicemail, 5 declined, 6 blocked, 7 answered elsewhere), number, name, where }, newest first.
        Api.On("calls.list", a => Task.Run<object>(async () =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var rows = await Content.Query(link.Serial, "content://call_log/calls", CallCols, "its calls", sort: "date DESC");
            return rows.Select(v => new { id = Content.Long(v[0]), date = Content.Long(v[1]), dur = Content.Long(v[2]), type = (int)Content.Long(v[3]), number = v[4] ?? "", name = v[5], where = v[6] })
                .Where(c => c.id > 0).ToList();
        }));

        // A call from the phone: placed at once with now, otherwise the number is put in its dialer. A call goes to
        // Android's own call service (other apps, Zoom for one, also take "call" and would make the phone ask
        // which app to use), or as a plain request where that service has another name.
        Api.On("calls.dial", async a =>
        {
            var link = Devices.Pick(a.Str("phone"));
            var tel = Adb.Quote("tel:" + Number(a.Str("number")).Replace("#", "%23"));
            bool now = a.Truthy("now");
            static bool Failed(ShellResult r) => r.Text.Contains("Error", StringComparison.Ordinal) || r.Text.Contains("Exception", StringComparison.Ordinal);
            var r = await Adb.Shell(link.Serial, now ? $"am start -a android.intent.action.CALL -d {tel} -p com.android.server.telecom" : $"am start -a android.intent.action.DIAL -d {tel}");
            if (now && Failed(r)) r = await Adb.Shell(link.Serial, $"am start -a android.intent.action.CALL -d {tel}");
            if (Failed(r)) throw new Bad("The phone did not start the call.");
            return true;
        });

        // [{ id, name, starred, phones: [{ number, label }], emails: [{ address, label }], org }], by name.
        Api.On("contacts.list", a => Task.Run<object>(async () =>
        {
            var link = Devices.Pick(a.Str("phone"));
            return (await People(link.Serial)).Select(p => new
            {
                p.id, p.name, p.starred, p.org,
                phones = p.phones.Select(x => new { number = x.value, x.label }),
                emails = p.emails.Select(x => new { address = x.value, x.label }),
            }).ToList();
        }));

        // Every contact into one vCard file in the received folder, which phones, Google Contacts and Outlook import.
        Api.On("contacts.export", a => Task.Run<object>(async () =>
        {
            var phone = a.Str("phone");
            var link = Devices.Pick(phone);
            var people = await People(link.Serial);
            if (people.Count == 0) throw new Bad("The phone has no contacts to save.");
            var name = Devices.Find(phone)?.Name ?? "phone";
            name = Regex.Replace(name, @"[\\/:*?""<>|]", "").Trim();
            Directory.CreateDirectory(Paths.Received);
            var file = Path.Combine(Paths.Received, $"Contacts from {name} {DateTime.Now:yyyy-MM-dd HHmm}.vcf");
            await File.WriteAllTextAsync(file, VCard(people), new UTF8Encoding(false));
            return new { path = file, count = people.Count };
        }));
    }

    sealed class Msg
    {
        public long id, thread, date;
        public bool mms, read;
        public int box;
        public string from, text;
        public List<Piece> parts;
    }
    sealed class Piece { public long id; public string type; }

    // A phone number as it may be dialled or texted: digits and + * # ( ) - . and spaces.
    static string Number(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length < 2 || s.Length > 40 || !Regex.IsMatch(s, @"^\+?[0-9*#(][0-9*#() .\-]*$")) throw new Bad($"\"{(s.Length > 40 ? s[..40] + "…" : s)}\" is not a phone number.");
        return Regex.Replace(s, @"[() .\-]", "");
    }

    // An MMS part's bytes (a picture, a business card's JSON), or null when it is gone or empty.
    public static async Task<byte[]> Part(string phone, long id)
    {
        if (id <= 0) throw new Bad("Which part?");
        var link = Devices.Pick(phone);
        if (!await parts.Enter()) throw new Busy();
        try
        {
            using var t = new CancellationTokenSource(30000);
            var b = await Adb.Exec(link.Serial, $"content read --uri content://mms/part/{id} 2>/dev/null", t.Token);
            return b.Length == 0 ? null : b;
        }
        finally { parts.Leave(); }
    }

    sealed class Person
    {
        public long id;
        public string name, org, title, nick, note, birthday, given, family, middle, prefix, suffix;
        public bool starred;
        public List<(string value, string label, string type)> phones = new(), emails = new(), addresses = new();
        public List<string> sites = new();
    }

    // The contacts, as the phone's Contacts app joins them: one per person, however many accounts hold them.
    static async Task<List<Person>> People(string serial)
    {
        var mimes = new[] { MimeName, MimePhone, MimeEmail, MimeOrg, MimePostal, MimeNote, MimeEvent, MimeWeb, MimeNick };
        var rows = await Content.Query(serial, "content://com.android.contacts/data", PeopleCols, "its contacts",
            $"mimetype IN ({string.Join(',', mimes.Select(m => "'" + m + "'"))})");
        var by = new Dictionary<long, Person>();
        foreach (var v in rows)
        {
            long id = Content.Long(v[0]);
            if (id <= 0) continue;
            if (!by.TryGetValue(id, out var p)) by[id] = p = new Person { id = id, name = v[8] };
            p.starred |= v[1] == "1";
            string data1 = v[9], label = v[4];
            int type = (int)Content.Long(v[3]);
            switch (v[2])
            {
                case MimeName:
                    p.given ??= v[3]; p.family ??= v[4]; p.prefix ??= v[5]; p.middle ??= v[6]; p.suffix ??= v[7];
                    break;
                case MimePhone when !string.IsNullOrWhiteSpace(data1):
                    var digits = Regex.Replace(data1, @"\D", "");
                    if (!p.phones.Any(x => Same(Regex.Replace(x.value, @"\D", ""), digits)))
                        p.phones.Add((data1.Trim(), PhoneLabel(type, label), PhoneType(type)));
                    break;
                case MimeEmail when !string.IsNullOrWhiteSpace(data1):
                    if (!p.emails.Any(x => x.value.Equals(data1.Trim(), StringComparison.OrdinalIgnoreCase)))
                        p.emails.Add((data1.Trim(), type switch { 1 => "Home", 2 => "Work", 4 => "Mobile", 0 when !string.IsNullOrEmpty(label) => label, _ => "Other" },
                            type switch { 1 => "HOME", 2 => "WORK", _ => "INTERNET" }));
                    break;
                case MimeOrg:
                    if (!string.IsNullOrWhiteSpace(data1)) p.org ??= data1.Trim();
                    if (!string.IsNullOrWhiteSpace(v[5])) p.title ??= v[5].Trim();
                    break;
                case MimePostal when !string.IsNullOrWhiteSpace(data1):
                    p.addresses.Add((data1.Trim(), null, type switch { 1 => "HOME", 2 => "WORK", _ => "OTHER" }));
                    break;
                case MimeNote when !string.IsNullOrWhiteSpace(data1):
                    p.note ??= data1;
                    break;
                case MimeEvent when type == 3 && !string.IsNullOrWhiteSpace(data1):
                    p.birthday ??= data1.Trim();
                    break;
                case MimeWeb when !string.IsNullOrWhiteSpace(data1):
                    p.sites.Add(data1.Trim());
                    break;
                case MimeNick when !string.IsNullOrWhiteSpace(data1):
                    p.nick ??= data1;
                    break;
            }
        }
        return by.Values.Where(p => !string.IsNullOrWhiteSpace(p.name) || p.phones.Count > 0 || p.emails.Count > 0)
            .Select(p => { p.name = string.IsNullOrWhiteSpace(p.name) ? p.phones.FirstOrDefault().value ?? p.emails.FirstOrDefault().value : p.name.Trim(); return p; })
            .OrderBy(p => p.name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // The same number written two ways: +91 98765 43210 and 098765-43210.
    static bool Same(string a, string b)
    {
        if (a.Length < 7 || b.Length < 7) return a == b;
        int n = Math.Min(10, Math.Min(a.Length, b.Length));
        return a[^n..] == b[^n..];
    }

    static string PhoneLabel(int type, string label) => type switch
    {
        1 => "Home", 2 => "Mobile", 3 => "Work", 4 => "Work fax", 5 => "Home fax", 6 => "Pager", 12 => "Main", 17 => "Work mobile",
        0 when !string.IsNullOrWhiteSpace(label) => label.Trim(), _ => "Other",
    };
    static string PhoneType(int type) => type switch { 1 => "HOME", 2 => "CELL", 3 => "WORK", 4 => "WORK,FAX", 5 => "HOME,FAX", 6 => "PAGER", 12 => "MAIN", 17 => "WORK,CELL", _ => "VOICE" };

    // vCard 3.0, one card a person, lines ending CRLF.
    static string VCard(List<Person> people)
    {
        static string E(string s) => (s ?? "").Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\n");
        var sb = new StringBuilder();
        void L(string s) => sb.Append(s).Append("\r\n");
        foreach (var p in people)
        {
            L("BEGIN:VCARD");
            L("VERSION:3.0");
            L("FN:" + E(p.name));
            L($"N:{E(p.family)};{E(p.given ?? (p.family == null ? p.name : null))};{E(p.middle)};{E(p.prefix)};{E(p.suffix)}");
            if (p.nick != null) L("NICKNAME:" + E(p.nick));
            foreach (var x in p.phones) L($"TEL;TYPE={x.type}:{E(x.value)}");
            foreach (var x in p.emails) L($"EMAIL;TYPE={x.type}:{E(x.value)}");
            if (p.org != null) L("ORG:" + E(p.org));
            if (p.title != null) L("TITLE:" + E(p.title));
            foreach (var x in p.addresses) L($"ADR;TYPE={x.type}:;;{E(x.value)};;;;");
            if (p.birthday != null && Regex.IsMatch(p.birthday, @"^(\d{4}|-)-\d{2}-\d{2}$")) L("BDAY:" + p.birthday);   // 1990-05-12, or --05-12 without the year
            foreach (var u in p.sites) L("URL:" + E(u));
            if (p.note != null) L("NOTE:" + E(p.note));
            if (p.starred) L("CATEGORIES:Starred");
            L("END:VCARD");
        }
        return sb.ToString();
    }
}
