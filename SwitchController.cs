using HidSharp;

namespace BatteryTray;

// ---------------------------------------------------------------------------
// Nintendo Switch controllers (VID 0x057E): Pro Controller (0x2009), Joy-Con L (0x2006), Joy-Con R (0x2007).
// Protocol as documented by dekuNukem/Nintendo_Switch_Reverse_Engineering (also used by SDL):
//  - Full input report 0x30 and subcommand reply 0x21 both carry the battery in byte [2] (report id at [0]):
//    high nibble = level (8 full, 6 medium, 4 low, 2 critical, 0 empty), bit 4 = charging
//  - After pairing a controller sends the "simple" report 0x3F, which has no battery. Then one read-only query is sent:
//    output report 0x01, subcommand 0x50 (get regulated voltage); the 0x21 reply carries the battery byte.
//    Nothing else is written: no mode change, no USB handshake, no rumble.
//  - Only 5 levels exist, so the value is shown as approximate ("~"). Critical and empty sit below the 10 % and 5 %
//    low-battery warnings on purpose.
//  - Names come from the product id: over Bluetooth the HID product string can be a generic "Wireless Gamepad".
// ---------------------------------------------------------------------------
internal static class SwitchController
{
    private const int Vid = 0x057E;
    private static readonly int[] Pids = { 0x2006, 0x2007, 0x2009 };

    private const byte ReportFull = 0x30, ReportReply = 0x21, SubcmdVoltage = 0x50;
    private static readonly byte[] NeutralRumble = { 0x00, 0x01, 0x40, 0x40, 0x00, 0x01, 0x40, 0x40 };
    private static byte _packet;

    private static readonly Dictionary<string, DeviceStatus> _lastGood = new();
    private static readonly HashSet<string> _failLogged = new();   // first failure per controller goes to the log

    internal static string NameOf(int pid) => pid switch
    {
        0x2006 => "Joy-Con (L)",
        0x2007 => "Joy-Con (R)",
        _ => "Pro Controller",
    };

    /// Battery byte -> (approximate %, charging). Null for an unknown level.
    internal static (int Percent, bool Charging)? Parse(byte b)
    {
        int? pct = (b >> 5) switch
        {
            0 => 3,     // empty
            1 => 8,     // critical
            2 => 25,    // low
            3 => 60,    // medium
            4 => 100,   // full
            _ => null,
        };
        return pct is int p ? (p, (b & 0x10) != 0) : null;
    }

    /// One entry per connected controller; empty when none.
    public static IReadOnlyList<DeviceStatus> Read()
    {
        var result = new List<DeviceStatus>();
        var devices = DeviceList.Local.GetHidDevices(Vid).Where(d => Pids.Contains(d.ProductID))
            .OrderBy(d => d.DevicePath).ToList();
        foreach (var dev in devices)
        {
            string name = NameOf(dev.ProductID);
            int same = result.Count(r => r.Name == name || r.Name.StartsWith(name + " "));
            if (same > 0) name += $" {same + 1}";   // two identical controllers still get separate panel rows
            result.Add(ReadOne(dev, name));
        }
        var paths = devices.Select(d => d.DevicePath).ToHashSet();
        foreach (var gone in _lastGood.Keys.Where(k => !paths.Contains(k)).ToList()) _lastGood.Remove(gone);
        _failLogged.RemoveWhere(k => !paths.Contains(k));
        return result;
    }

    private static DeviceStatus ReadOne(HidDevice dev, string name)
    {
        // Bluetooth classic HID paths carry the HID service GUID; USB paths carry "vid_057e"
        bool bluetooth = dev.DevicePath.Contains("00001124", StringComparison.OrdinalIgnoreCase);
        string conn = bluetooth ? Notes.Wireless : Notes.Cable;
        byte? battery = null;
        string? failure = null;
        try
        {
            var cfg = new OpenConfiguration();
            cfg.SetOption(OpenOption.Exclusive, false);
            using var s = dev.Open(cfg);
            s.ReadTimeout = 150;
            s.WriteTimeout = 500;
            var buf = new byte[dev.GetMaxInputReportLength()];

            battery = Listen(s, buf, 2);   // a game or Steam may already have the controller in full report mode
            if (battery is null && dev.GetMaxOutputReportLength() > 11)
            {
                var req = new byte[dev.GetMaxOutputReportLength()];
                req[0] = 0x01;
                req[1] = (byte)(_packet++ & 0x0F);
                NeutralRumble.CopyTo(req, 2);
                req[10] = SubcmdVoltage;
                s.Write(req);
                battery = Listen(s, buf, 4);
            }
            if (battery is null) failure = "no 0x30/0x21 report, last bytes " + Log.Hex(buf);
        }
        catch (Exception ex) { failure = ex.Message; }
        if (failure is not null)
        {
            if (_failLogged.Add(dev.DevicePath)) Log.W($"[Switch] {name}: no battery reading ({failure}) {dev.DevicePath}");
            else Log.Debug($"[Switch] {name}: {failure}");
        }

        if (battery is byte b && Parse(b) is var (pct, charging))
        {
            var d = new DeviceStatus(DeviceKind.Gamepad, name, pct, charging, Notes.Make(conn, charging, full: pct == 100),
                Wired: !bluetooth, Approx: true);
            if (!_lastGood.ContainsKey(dev.DevicePath)) Log.W($"[Switch] {name} connected: battery=0x{b:X2} via {conn}");
            _lastGood[dev.DevicePath] = d;
            return d;
        }
        // No reading this time (busy, asleep): keep the last one; a cabled controller without one still shows "USB cable"
        if (_lastGood.TryGetValue(dev.DevicePath, out var last)) return last;
        return new(DeviceKind.Gamepad, name, null, false, bluetooth ? L.T("Pil düzeyi alınamadı", "Battery level unavailable") : conn,
            Wired: !bluetooth);
    }

    /// Reads up to `tries` reports and returns the battery byte of the first full report or subcommand reply.
    private static byte? Listen(HidStream s, byte[] buf, int tries)
    {
        for (int i = 0; i < tries; i++)
        {
            int n;
            try { n = s.Read(buf); }
            catch (TimeoutException) { continue; }
            if (n > 2 && buf[0] is ReportFull or ReportReply) return buf[2];
        }
        return null;
    }
}
