using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using Ogs.Telemetry.Monitor.Controls;

namespace Ogs.Telemetry.Monitor;

/// <summary>Attitude drawing: body axes against fixed world axes, or an
/// aircraft horizon.</summary>
public enum AttitudeMode { World, Horizon }

/// <summary>
/// Presents a <see cref="StreamTracker"/> for <c>MonitorView</c>. The host
/// owns the tracker (and whatever feeds it); the view calls
/// <see cref="Refresh"/> on a UI timer. Rows update in place and lists are
/// only rebuilt when their membership changes, so a 30 Hz refresh is cheap.
/// </summary>
public sealed class MonitorViewModel : Observable
{
    const double StandardGravity = 9.80665;
    readonly StreamTracker _tracker;
    long _lastLogSeq;
    string _objectsSignature = "", _eventsSignature = "", _findingsSignature = "", _channelsSignature = "";

    public MonitorViewModel(StreamTracker tracker) => _tracker = tracker;

    public StreamTracker Tracker => _tracker;

    public ObservableCollection<ObjectItem> Objects { get; } = new();
    public ObservableCollection<ChannelRow> Channels { get; } = new();
    public ObservableCollection<LogRow> Log { get; } = new();
    public ObservableCollection<EventRow> Events { get; } = new();
    public ObservableCollection<FindingRow> Findings { get; } = new();

    /// <summary>Raised after <see cref="Refresh"/> appends log lines.</summary>
    public event Action? LogAppended;

    ObjectItem? _selected;
    /// <summary>The object shown in detail. Follows the newest session's
    /// primary until the user picks one.</summary>
    public ObjectItem? SelectedObject
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            if (!_selecting) _followPrimary = value is null;
            _channelsSignature = "";
        }
    }
    bool _followPrimary = true, _selecting;

    string? _preferredSource;
    public string? PreferredSource
    {
        get => _preferredSource;
        set
        {
            if (!Set(ref _preferredSource, value)) return;
            _followPrimary = true;
        }
    }

    // ---- Selected object ---------------------------------------------------

    string _game = "Waiting for a sender…";
    public string GameName { get => _game; private set => Set(ref _game, value); }

    string _sessionInfo = "Listening for OGS-TS discovery frames on the local network.";
    public string SessionInfo { get => _sessionInfo; private set => Set(ref _sessionInfo, value); }

    bool _hasSession;
    public bool HasSession { get => _hasSession; private set => Set(ref _hasSession, value); }

    string _objectTitle = "";
    public string ObjectTitle { get => _objectTitle; private set => Set(ref _objectTitle, value); }

    string _objectInfo = "";
    public string ObjectInfo { get => _objectInfo; private set => Set(ref _objectInfo, value); }

    bool _poseLive;
    public bool PoseLive { get => _poseLive; private set => Set(ref _poseLive, value); }

    double _yaw, _pitch, _roll;
    public double Yaw { get => _yaw; private set => Set(ref _yaw, value); }
    public double Pitch { get => _pitch; private set => Set(ref _pitch, value); }
    public double Roll { get => _roll; private set => Set(ref _roll, value); }

    string _yawText = "—", _pitchText = "—", _rollText = "—", _positionText = "—", _rateText = "—";
    public string YawText { get => _yawText; private set => Set(ref _yawText, value); }
    public string PitchText { get => _pitchText; private set => Set(ref _pitchText, value); }
    public string RollText { get => _rollText; private set => Set(ref _rollText, value); }
    public string PositionText { get => _positionText; private set => Set(ref _positionText, value); }
    public string RateText { get => _rateText; private set => Set(ref _rateText, value); }

    string _stateText = "";
    public string StateText
    {
        get => _stateText;
        private set { Set(ref _stateText, value); Raise(nameof(HasState)); }
    }
    public bool HasState => StateText.Length > 0;

    string _dynamicsSource = "no dynamics";
    public string DynamicsSource { get => _dynamicsSource; private set => Set(ref _dynamicsSource, value); }

    string _angularText = "—", _gravityText = "—";
    public string AngularText { get => _angularText; private set => Set(ref _angularText, value); }
    public string GravityText { get => _gravityText; private set => Set(ref _gravityText, value); }

    // ---- Motion views --------------------------------------------------------

    Quaternion _orientation = Quaternion.Identity;
    public Quaternion Orientation { get => _orientation; private set => Set(ref _orientation, value); }

    /// <summary>Where the world-view box sits: the object's linear acceleration (zero without dynamics).</summary>
    Vector3 _boxOffset;
    public Vector3 BoxOffset { get => _boxOffset; private set => Set(ref _boxOffset, value); }

    string _forceText = "—";
    /// <summary>Surge, sway and heave as the object feels them, in g.</summary>
    public string ForceText { get => _forceText; private set => Set(ref _forceText, value); }

    // The track and the strip-chart lanes are built from the last 30 s of history: ten arrays of
    // thousands of samples. Refresh runs thirty times a second whether or not anything shows them,
    // so it keeps the history it was given and the arrays are made when a view reads them (a view
    // that is not on screen does not). The track notifies five times a second: the view that draws
    // it redraws no faster, and a trail does not move in 33 ms.
    string? _historyKey;
    static readonly long TrackEvery = System.Diagnostics.Stopwatch.Frequency / 5;
    long _trackRaisedAt;

    IReadOnlyList<Vector3> _track = Array.Empty<Vector3>();
    bool _trackStale;
    public IReadOnlyList<Vector3> Track
    {
        get
        {
            if (_trackStale) { _trackStale = false; _track = BuildTrack(History()); }
            return _track;
        }
    }

    IReadOnlyList<StripLane> _lanes = Array.Empty<StripLane>();
    bool _lanesStale;
    public IReadOnlyList<StripLane> Lanes
    {
        get
        {
            if (_lanesStale) { _lanesStale = false; _lanes = BuildLanes(History()); }
            return _lanes;
        }
    }

    double _now;
    /// <summary>Right edge of the strip chart, on the history's time axis.</summary>
    public double Now { get => _now; private set => Set(ref _now, value); }

    public double HistorySeconds => StreamTracker.HistoryWindow.TotalSeconds;

    AttitudeMode _mode = AttitudeMode.World;
    /// <summary>How attitude is drawn. Defaults to the horizon for aircraft
    /// and world axes for everything else when an object is selected.</summary>
    public AttitudeMode Mode
    {
        get => _mode;
        set
        {
            if (!Set(ref _mode, value)) return;
            Raise(nameof(IsWorldMode)); Raise(nameof(IsHorizonMode));
            Raise(nameof(UseAxes)); Raise(nameof(UseHorizon));
        }
    }

    // One per mode button: checking one selects it; unchecking the selected
    // one is refused (the button re-reads true), so exactly one stays on.
    public bool IsWorldMode { get => Mode == AttitudeMode.World; set => Select(AttitudeMode.World, value, nameof(IsWorldMode)); }
    public bool IsHorizonMode { get => Mode == AttitudeMode.Horizon; set => Select(AttitudeMode.Horizon, value, nameof(IsHorizonMode)); }

    void Select(AttitudeMode mode, bool on, string property)
    {
        if (on) Mode = mode;
        else if (Mode == mode) Raise(property);
    }

    public bool UseHorizon => Mode == AttitudeMode.Horizon;
    public bool UseAxes => Mode != AttitudeMode.Horizon;

    bool _nearVertical;
    /// <summary>Nose within 5° of straight up or down: yaw and roll angles are ill-defined.</summary>
    public bool NearVertical { get => _nearVertical; private set => Set(ref _nearVertical, value); }

    string? _viewKey;

    // ---- Stream ------------------------------------------------------------

    string _stats = "";
    public string StatsText { get => _stats; private set => Set(ref _stats, value); }

    int _warnings, _notes;
    public int WarningCount { get => _warnings; private set { if (Set(ref _warnings, value)) FindingsChanged(); } }
    public int NoteCount { get => _notes; private set { if (Set(ref _notes, value)) FindingsChanged(); } }
    public bool NoFindings => WarningCount + NoteCount == 0;
    void FindingsChanged() { Raise(nameof(FindingsHeader)); Raise(nameof(NoFindings)); }
    public string FindingsHeader => WarningCount + NoteCount == 0
        ? "Conformance ✓"
        : $"Conformance ({WarningCount} warning{(WarningCount == 1 ? "" : "s")}, {NoteCount} note{(NoteCount == 1 ? "" : "s")})";

    string _eventsHeader = "Events";
    public string EventsHeader { get => _eventsHeader; private set => Set(ref _eventsHeader, value); }

    // ---- Refresh -----------------------------------------------------------

    public void Clear()
    {
        _tracker.Clear();
        Log.Clear();
        _lastLogSeq = 0;
        _followPrimary = true;
        Refresh();
    }

    public void Refresh()
    {
        var s = _tracker.Snapshot();
        RefreshObjects(s);
        var (session, obj) = Find(s, _selected?.Key);
        RefreshSession(session);
        RefreshObject(obj);
        RefreshLog(s);
        RefreshEvents(s);
        RefreshFindings(s);
        var st = s.Stats;
        StatsText = Inv($"{st.MotionFramesPerSecond:0} motion/s · {st.DiscoveryFrames} discovery · {st.MotionFrames} motion · {st.EventFrames} event")
            + (st.Foreign > 0 ? Inv($" · {st.Foreign} foreign") : "")
            + (st.DecodeErrors > 0 ? Inv($" · {st.DecodeErrors} decode errors") : "");
    }

    void RefreshObjects(MonitorSnapshot s)
    {
        var all = s.Sessions.SelectMany(sv => sv.Objects.Select(o => (sv, o))).ToList();
        string sig = string.Join("\n", all.Select(x => x.o.Key));
        if (sig != _objectsSignature)
        {
            _objectsSignature = sig;
            string? keep = _selected?.Key;
            _selecting = true;
            Objects.Clear();
            foreach (var (_, o) in all) Objects.Add(new ObjectItem(o.Key, o.Name, o.Primary));
            SelectedObject = Objects.FirstOrDefault(i => i.Key == keep);
            _selecting = false;
        }
        foreach (var (sv, o) in all)
        {
            var item = Objects.FirstOrDefault(i => i.Key == o.Key);
            if (item is null) continue;
            item.IsLive = o.MotionRateHz > 0;
            item.Detail = $"{SenderName(sv)} · {Label(o)}" + (o.MotionRateHz > 0 ? Inv($" · {o.MotionRateHz:0} Hz") : "");
        }
        // Follow the sender that's streaming. Sessions order by latest
        // discovery, and two senders re-announce in turn, so "newest" alone
        // flips between them: stay on the current object while its motion
        // is live, else take the newest session that has live motion.
        var preferred = s.Sessions.FirstOrDefault(sv => sv.Source == _preferredSource);
        var current = all.FirstOrDefault(x => x.o.Key == _selected?.Key).o;
        if ((_followPrimary || _selected is null) && (preferred is not null || current is not { MotionRateHz: > 0 }))
        {
            var newest = preferred
                         ?? s.Sessions.FirstOrDefault(sv => sv.Objects.Any(o => o.MotionRateHz > 0))
                         ?? s.Sessions.FirstOrDefault();
            var primary = newest?.Objects.FirstOrDefault(o => o.Primary) ?? newest?.Objects.FirstOrDefault();
            var target = primary is null ? null : Objects.FirstOrDefault(i => i.Key == primary.Key);
            if (target != _selected)
            {
                _selecting = true;
                SelectedObject = target;
                _selecting = false;
            }
        }
    }

    static (SessionView?, ObjectView?) Find(MonitorSnapshot s, string? key)
    {
        if (key is null) return (s.Sessions.FirstOrDefault(), null);
        foreach (var sv in s.Sessions)
            foreach (var o in sv.Objects)
                if (o.Key == key) return (sv, o);
        return (s.Sessions.FirstOrDefault(), null);
    }

    void RefreshSession(SessionView? sv)
    {
        HasSession = sv is not null;
        if (sv is null)
        {
            GameName = "Waiting for a sender…";
            SessionInfo = "Listening for OGS-TS discovery frames on the local network.";
            return;
        }
        GameName = SenderName(sv);
        var started = DateTimeOffset.FromUnixTimeMilliseconds(sv.SessionStartUnixUs / 1000).ToLocalTime();
        var pages = sv.PageCount > 1 ? $" · pages {sv.PagesSeen}/{sv.PageCount}" : "";
        var air = sv.HasAtmosphere
            ? string.Create(CultureInfo.InvariantCulture,
                $"air {sv.AirDensity:0.###} kg/m³ · {sv.Temperature:0.#} °C · {sv.Pressure:0} Pa")
            : "no atmosphere declared";
        var rate = sv.DeclaredMotionRateHz > 0
            ? string.Create(CultureInfo.InvariantCulture, $"declares {sv.DeclaredMotionRateHz:0.#} Hz · ")
            : "";
        var loss = sv.MotionFramesLost > 0
            ? string.Create(CultureInfo.InvariantCulture,
                $"motion loss {sv.MotionLossFraction:P0} ({sv.MotionFramesLost} frames in {sv.MotionLossSpanSeconds:0} s) · ")
            : "";
        var jitter = sv.JitterP95Ms is { } p95
            ? string.Create(CultureInfo.InvariantCulture,
                $"delay variation {sv.JitterP50Ms:0} ms typical, {p95:0} ms p95, {sv.JitterMaxMs:0} ms max" +
                $" · apparent delay {sv.ApparentDelayMs:0} ms (assumes synced clocks) · ")
            : "";
        SessionInfo = string.Create(CultureInfo.InvariantCulture,
            $"{Where(sv)}schema {sv.SchemaVersion} · {sv.Medium} · session from {started:HH:mm:ss} · " +
            $"discovery {sv.DiscoveryAgeSeconds:0.0} s ago ({sv.DiscoveryCount}) · " +
            $"generation {sv.Generation}{pages} · {rate}{loss}{jitter}{air}");
    }

    /// <summary>Game name, then the instance label that tells several
    /// instances apart (implementation-udp.md § Senders and sessions).</summary>
    static string SenderName(SessionView sv)
    {
        var game = sv.GameName.Length == 0 ? "(unnamed game)" : sv.GameName;
        return sv.InstanceLabel.Length > 0 ? $"{game} ({sv.InstanceLabel})" : game;
    }

    static string Where(SessionView sv)
    {
        var host = sv.Host.Length > 0 ? sv.Host : "";
        var src = sv.Source.Length > 0 ? sv.Source : "";
        var parts = new[] { host, src }.Where(p => p.Length > 0).ToArray();
        return parts.Length == 0 ? "" : string.Join(" · ", parts) + " · ";
    }

    void RefreshObject(ObjectView? o)
    {
        if (o is null)
        {
            ObjectTitle = "";
            ObjectInfo = "";
            StateText = "";
            PoseLive = false;
            YawText = PitchText = RollText = PositionText = RateText = "—";
            DynamicsSource = "no dynamics";
            AngularText = GravityText = ForceText = "—";
            BoxOffset = Vector3.Zero;
            if (_historyKey is not null)
            {
                _historyKey = null;
                _trackStale = _lanesStale = false;
                _track = Array.Empty<Vector3>();
                _lanes = Array.Empty<StripLane>();
                Raise(nameof(Track));
                Raise(nameof(Lanes));
            }
            NearVertical = false;
            _viewKey = null;
            if (Channels.Count > 0) Channels.Clear();
            _channelsSignature = "";
            return;
        }

        ObjectTitle = o.Name + (o.Primary ? "  ★ primary" : "");
        ObjectInfo = string.Join(" · ", new[]
        {
            Label(o),
            o.Location,
            o.DrivePointCount > 0 ? $"{o.DrivePointCount} drive points" : "",
            o.Timestamp is double t ? string.Create(CultureInfo.InvariantCulture, $"t {t:0.00} s") : "",
        }.Where(x => x.Length > 0));
        StateText = string.Join(" · ", new[]
        {
            o.Paused ? "PAUSED" : "",
            o.NotInControl ? "NOT IN CONTROL" : "",
        }.Where(x => x.Length > 0));
        RateText = o.MotionRateHz > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{o.MotionRateHz:0} Hz")
            : double.IsFinite(o.MotionAgeSeconds)
                ? string.Create(CultureInfo.InvariantCulture, $"stalled {o.MotionAgeSeconds:0} s")
                : "no motion yet";

        PoseLive = o.Pose is not null && o.MotionAgeSeconds < 2;
        if (o.Pose is { } p)
        {
            Yaw = p.Yaw; Pitch = p.Pitch; Roll = p.Roll;
            YawText = Deg(p.Yaw); PitchText = Deg(p.Pitch); RollText = Deg(p.Roll);
            PositionText = Vec(p.Position, "0.00") + " m";
        }
        else
        {
            YawText = PitchText = RollText = PositionText = "—";
        }

        GravityText = Vec(o.EffectiveGravity, "0.##") + " m/s²" + (o.LocalGravity ? " (local)" : "");
        if (o.Key != _viewKey)
        {
            _viewKey = o.Key;
            Mode = o.Type == "aircraft" ? AttitudeMode.Horizon : AttitudeMode.World;
        }
        RefreshMotionViews(o);
        if (o.Dynamics is { } d)
        {
            DynamicsSource = d.Source == "bodyDynamics" ? "bodyDynamics (as sent)" : "specific force from kinematics";
            var f = d.SpecificForce;
            ForceText = string.Create(CultureInfo.InvariantCulture,
                $"surge {f.Z / StandardGravity:+0.00;-0.00;0.00} · sway {f.X / StandardGravity:+0.00;-0.00;0.00} · heave {f.Y / StandardGravity:+0.00;-0.00;0.00} g");
            BoxOffset = o.Pose is { } pose
                ? Ogs.Telemetry.Monitor.BoxOffset.FromSpecificForce(f, pose.Orientation, o.EffectiveGravity)
                : Vector3.Zero;
            AngularText = d.AngularVelocity is { } w
                ? string.Create(CultureInfo.InvariantCulture,
                    $"pitch {w.X * 180 / Math.PI:+0.0;-0.0} · yaw {w.Y * 180 / Math.PI:+0.0;-0.0} · roll {w.Z * 180 / Math.PI:+0.0;-0.0} °/s")
                : "—";
        }
        else
        {
            DynamicsSource = "no dynamics (pose only)";
            AngularText = ForceText = "—";
            BoxOffset = Vector3.Zero;
        }

        string sig = o.Key + "\n" + string.Join(",", o.Channels.Select(c => $"{c.Id}:{c.Name}:{c.Unit}:{c.Min}:{c.Max}"));
        if (sig != _channelsSignature)
        {
            _channelsSignature = sig;
            Channels.Clear();
            foreach (var c in o.Channels) Channels.Add(new ChannelRow(c));
        }
        else
        {
            for (int i = 0; i < o.Channels.Count; i++) Channels[i].Update(o.Channels[i]);
        }
    }

    void RefreshMotionViews(ObjectView o)
    {
        Now = _tracker.Now();
        if (o.Pose is { } p)
        {
            Orientation = p.Orientation;
            NearVertical = MathF.Abs(p.Pitch) > 85f;
        }
        _historyKey = o.Key;
        _lanesStale = true;
        Raise(nameof(Lanes));
        long at = System.Diagnostics.Stopwatch.GetTimestamp();
        if (at - _trackRaisedAt >= TrackEvery)
        {
            _trackRaisedAt = at;
            _trackStale = true;
            Raise(nameof(Track));
        }
    }

    // the history is fetched when a view reads (it is a locked copy of 30 s of samples)
    IReadOnlyList<MotionSample>? History() => _historyKey is { } key ? _tracker.History(key) : null;

    static Vector3[] BuildTrack(IReadOnlyList<MotionSample>? history)
    {
        if (history is null) return Array.Empty<Vector3>();
        var track = new Vector3[history.Count];
        for (int i = 0; i < track.Length; i++) track[i] = history[i].Position;
        return track;
    }

    static IReadOnlyList<StripLane> BuildLanes(IReadOnlyList<MotionSample>? history)
    {
        if (history is null) return Array.Empty<StripLane>();
        int n = history.Count;
        var t = new double[n];
        double[] roll = new double[n], pitch = new double[n], yawRate = new double[n],
                 surge = new double[n], sway = new double[n], heave = new double[n], height = new double[n];
        for (int i = 0; i < n; i++)
        {
            var h = history[i];
            t[i] = h.At;
            roll[i] = h.Roll;
            pitch[i] = h.Pitch;
            height[i] = h.Position.Y;
            yawRate[i] = h.AngularVelocity is { } w ? w.Y * 180 / Math.PI : double.NaN;
            if (h.SpecificForce is { } f)
            {
                sway[i] = f.X / StandardGravity;
                heave[i] = f.Y / StandardGravity;
                surge[i] = f.Z / StandardGravity;
            }
            else surge[i] = sway[i] = heave[i] = double.NaN;
        }
        const string Deg1 = "+0.0;-0.0;0.0", G2 = "+0.00;-0.00;0.00";
        return new[]
        {
            new StripLane("roll", "°", t, roll, 2, Last(roll, Deg1, "°")),
            new StripLane("pitch", "°", t, pitch, 2, Last(pitch, Deg1, "°")),
            new StripLane("yaw rate", "°/s", t, yawRate, 5, Last(yawRate, Deg1, "°/s")),
            new StripLane("surge  z", "g", t, surge, 0.1, Last(surge, G2, "g")),
            new StripLane("sway   x", "g", t, sway, 0.1, Last(sway, G2, "g")),
            new StripLane("heave  y", "g", t, heave, 0.1, Last(heave, G2, "g")),
            new StripLane("height", "m", t, height, 1, Last(height, "0.00", "m")),
        };
    }

    static string Last(double[] v, string format, string unit)
    {
        for (int i = v.Length - 1; i >= 0; i--)
            if (!double.IsNaN(v[i])) return v[i].ToString(format, CultureInfo.InvariantCulture) + " " + unit;
        return "—";
    }

    void RefreshLog(MonitorSnapshot s)
    {
        bool appended = false;
        foreach (var line in s.Log)
        {
            if (line.Seq <= _lastLogSeq) continue;
            Log.Add(new LogRow(line));
            _lastLogSeq = line.Seq;
            appended = true;
        }
        while (Log.Count > StreamTracker.MaxLogLines) Log.RemoveAt(0);
        if (appended) LogAppended?.Invoke();
    }

    void RefreshEvents(MonitorSnapshot s)
    {
        string sig = s.Events.Count == 0 ? "" : $"{s.Events.Count}:{s.Events[0].Id}:{s.Events.Sum(e => e.Copies)}";
        if (sig == _eventsSignature) return;
        _eventsSignature = sig;
        Events.Clear();
        foreach (var e in s.Events) Events.Add(new EventRow(e));
        EventsHeader = s.Events.Count == 0 ? "Events" : $"Events ({s.Events.Count})";
    }

    void RefreshFindings(MonitorSnapshot s)
    {
        WarningCount = s.Findings.Count(f => f.Severity == Severity.Warning);
        NoteCount = s.Findings.Count - WarningCount;
        // ages tick every second; rebuild at most that often
        string sig = string.Join("|", s.Findings.Select(f => $"{f.Rule}:{f.Message}:{f.Count}:{(int)f.AgeSeconds}"));
        if (sig == _findingsSignature) return;
        _findingsSignature = sig;
        Findings.Clear();
        foreach (var f in s.Findings) Findings.Add(new FindingRow(f));
    }

    static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    static string Label(ObjectView o) => o.TypeLabel.Length > 0 ? $"{o.Type} · {o.TypeLabel}" : o.Type;
    static string Deg(float v) => (v + 0f).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + "°";
    static string Vec(Vector3 v, string f) =>
        $"({v.X.ToString(f, CultureInfo.InvariantCulture)}, {v.Y.ToString(f, CultureInfo.InvariantCulture)}, {v.Z.ToString(f, CultureInfo.InvariantCulture)})";
}
