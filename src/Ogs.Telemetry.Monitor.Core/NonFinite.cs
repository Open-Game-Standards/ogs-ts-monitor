using CapnpGen;

namespace Ogs.Telemetry.Monitor;

static class NonFinite
{
    static bool Bad(params float[] values) => values.Any(v => !float.IsFinite(v));
    static bool Bad(CapnpGen.Vector3.READER v) => Bad(v.X, v.Y, v.Z);

    public static IEnumerable<string> In(MotionObject.READER o)
    {
        var q = o.Orientation;
        if (Bad(o.Position)) yield return "position";
        if (Bad(q.X, q.Y, q.Z, q.W)) yield return "orientation";
        if (o.which == MotionObject.WHICH.BodyDynamics &&
                (Bad(o.BodyDynamics.SpecificForce) || Bad(o.BodyDynamics.AngularVelocity)) ||
            o.which == MotionObject.WHICH.Kinematics &&
                (Bad(o.Kinematics.Velocity) || Bad(o.Kinematics.Acceleration)))
            yield return "dynamics";
        if (o.LocalGravity.which == MotionObject.localGravity.WHICH.Vector && Bad(o.LocalGravity.Vector))
            yield return "local gravity";
        foreach (var point in o.DrivePoints)
            if (Bad(point)) yield return $"drive point {point.Id} state";
    }

    static bool Bad(DrivePoint.READER p) => p.which switch
    {
        DrivePoint.WHICH.Wheel => Bad(p.Wheel),
        DrivePoint.WHICH.Propeller => Bad(p.Propeller.Rpm) ||
            p.Propeller.which == PropellerState.WHICH.Extended &&
                Bad(p.Propeller.Extended.Pitch, p.Propeller.Extended.Thrust),
        DrivePoint.WHICH.Jet => Bad(p.Jet.Throttle) ||
            p.Jet.which == JetState.WHICH.Thrust && Bad(p.Jet.Thrust),
        DrivePoint.WHICH.Sail => Bad(p.Sail.Sheet, p.Sail.Angle),
        DrivePoint.WHICH.Leg => Bad(p.Leg.Phase) || p.Leg.which == LegState.WHICH.Force && Bad(p.Leg.Force),
        DrivePoint.WHICH.Wing => Bad(p.Wing.FlapAngle) ||
            p.Wing.which == WingState.WHICH.Force && Bad(p.Wing.Force),
        DrivePoint.WHICH.Generic => p.Generic.which == GenericState.WHICH.Force && Bad(p.Generic.Force),
        _ => false,
    };

    static bool Bad(WheelState.READER w) =>
        w.which == WheelState.WHICH.Tyre && Bad(w.Tyre.Pressure, w.Tyre.Temperature, w.Tyre.Wear) ||
        w.Rpm.which == WheelState.rpm.WHICH.Value && Bad(w.Rpm.Value) ||
        w.Slip.which == WheelState.slip.WHICH.Value && Bad(w.Slip.Value) ||
        w.Compression.which == WheelState.compression.WHICH.Value && Bad(w.Compression.Value) ||
        w.SteerAngle.which == WheelState.steerAngle.WHICH.Value && Bad(w.SteerAngle.Value) ||
        w.LoadForce.which == WheelState.loadForce.WHICH.Value && Bad(w.LoadForce.Value) ||
        w.DamperVelocity.which == WheelState.damperVelocity.WHICH.Value && Bad(w.DamperVelocity.Value) ||
        w.Torque.which == WheelState.torque.WHICH.Value && Bad(w.Torque.Value) ||
        w.BrakePressure.which == WheelState.brakePressure.WHICH.Value && Bad(w.BrakePressure.Value);

    public static bool InEnvironment(DiscoveryFrame.READER d)
    {
        var env = d.Environment;
        var air = env.Atmosphere.Known;
        return Bad(d.MotionRateHz, env.Gravity) ||
            env.Atmosphere.which == CapnpGen.Environment.atmosphere.WHICH.Known &&
                Bad(air.AirDensity, air.Temperature, air.Pressure) ||
            env.which == CapnpGen.Environment.WHICH.GravityVector && Bad(env.GravityVector);
    }

    public static IEnumerable<string> In(ObjectDescriptor.READER o)
    {
        foreach (var c in o.Channels)
            if (c.which == ChannelDescriptor.WHICH.Range &&
                (!double.IsFinite(c.Range.Min) || !double.IsFinite(c.Range.Max)))
                yield return $"range of {c.Name}";
        foreach (var p in o.DrivePoints)
        {
            var wheel = p.Wheel;
            if (Bad(p.Offset) ||
                p.which == DrivePointDescriptor.WHICH.Wheel && Bad(wheel.Radius) ||
                p.which == DrivePointDescriptor.WHICH.Propeller && Bad(p.Propeller.Diameter))
                yield return $"drive point {p.Id} declaration";
        }
    }

    public static bool In(Event.READER e) =>
        Bad(e.Intensity, e.Duration) || e.which == Event.WHICH.Direction && Bad(e.Direction);
}
