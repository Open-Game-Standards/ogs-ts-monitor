using Ogs.Telemetry;
using Ogs.Telemetry.Monitor;
using Ogs.Telemetry.Schema;
using Ogs.Telemetry.Wire;

namespace Ogs.Telemetry.Monitor.Tests;

public class NewRuleTests
{
    readonly StreamTracker _tracker = new(() => 0, 1_000_000);

    void Send(FrameType type, WireStruct frame) =>
        Assert.True(_tracker.Ingest(CanonicalEncoder.EncodeDatagram(type, frame)));

    void Declare(params (string Name, ChannelType Type)[] channels) => Send(FrameType.Discovery, new DiscoveryFrame
    {
        SchemaVersion = 1,
        GameName = "test",
        SessionStartUnixUs = 1,
        Environment = { Gravity = 9.81f },
        Objects = new List<ObjectDescriptor>
        {
            new()
            {
                Name = "car",
                Primary = true,
                Channels = channels.Select((c, i) => new ChannelDescriptor { Id = (ushort)i, Name = c.Name, Type = c.Type }).ToList(),
            },
        },
    });

    static MotionObject Car(params ChannelValue[] values) => new()
    {
        Name = "car",
        Orientation = { W = 1 },
        Channels = values.ToList(),
    };

    static MotionFrame Motion(MotionObject car, double timestamp = 1, ushort part = 0, ushort parts = 0) => new()
    {
        Timestamp = timestamp,
        Part = part,
        PartCount = parts,
        Objects = new List<MotionObject> { car },
    };

    static ChannelValue Number(int id, float value) => new() { Id = (ushort)id, Number = value };

    string[] Messages(string rule) =>
        _tracker.Snapshot().Findings.Where(f => f.Rule == rule).Select(f => f.Message).ToArray();

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void Non_finite_numbers_in_motion_are_flagged_and_stay_out_of_the_history(float bad)
    {
        Declare(("engine.rpm", ChannelType.Number));
        var car = Car(Number(0, bad));
        car.Position.X = bad;
        car.Orientation.Y = bad;
        var dynamics = car.InitBodyDynamics();
        dynamics.AngularVelocity.Z = bad;
        car.LocalGravity.InitVector().Y = bad;
        var point = new DrivePoint { Id = 0 };
        var slip = point.InitWheel().Slip;
        slip.Value = bad;
        car.DrivePoints = new List<DrivePoint> { point };

        Send(FrameType.Motion, Motion(car));

        var messages = Messages("non-finite");
        foreach (var field in new[] { "engine.rpm", "position", "orientation", "dynamics", "local gravity", "drive point 0" })
            Assert.Contains(messages, m => m.Contains(field));
        Assert.Empty(_tracker.History(_tracker.Snapshot().Sessions[0].Objects[0].Key));
    }

    [Fact]
    public void Non_finite_numbers_in_discovery_and_events_are_flagged()
    {
        var discovery = new DiscoveryFrame
        {
            SchemaVersion = 1,
            GameName = "test",
            SessionStartUnixUs = 1,
            Environment = { Gravity = float.NaN },
            Objects = new List<ObjectDescriptor> { new() { Name = "car", Primary = true } },
        };
        var channel = new ChannelDescriptor { Id = 0, Name = "engine.rpm", Type = ChannelType.Number };
        channel.InitRange().Max = double.PositiveInfinity;
        discovery.Objects[0].Channels = new List<ChannelDescriptor> { channel };
        Send(FrameType.Discovery, discovery);
        Send(FrameType.Event, new EventFrame
        {
            Timestamp = 1,
            Events = new List<Event> { new() { Id = 1, Name = "collision.impact", Intensity = 1, Duration = float.NaN } },
        });

        var messages = Messages("non-finite");
        foreach (var field in new[] { "environment", "range of engine.rpm", "collision.impact" })
            Assert.Contains(messages, m => m.Contains(field));
    }

    [Fact]
    public void A_clean_stream_raises_neither_finding()
    {
        Declare(("ffb.steering.torque", ChannelType.Number), ("ffb.pitch.travel", ChannelType.Number), ("engine.rpm", ChannelType.Number));
        Send(FrameType.Motion, Motion(Car(Number(0, 1))));

        Assert.Empty(Messages("non-finite"));
        Assert.Empty(Messages("force-every-frame"));
    }

    [Theory]
    [InlineData("haptics.stallBuffet.amplitude")]
    [InlineData("ffb.steering.torque")]
    public void A_force_or_vibration_channel_missing_from_a_tick_is_flagged(string name)
    {
        Declare((name, ChannelType.Number));

        Send(FrameType.Motion, Motion(Car()));

        Assert.Contains(name, Assert.Single(Messages("force-every-frame")));
    }

    [Fact]
    public void A_split_tick_is_judged_only_once_every_part_has_arrived()
    {
        Declare(("engine.rpm", ChannelType.Number), ("ffb.steering.torque", ChannelType.Number));

        Send(FrameType.Motion, Motion(Car(Number(0, 1)), timestamp: 1, part: 0, parts: 2));
        Send(FrameType.Motion, Motion(Car(Number(0, 1)), timestamp: 2, part: 0, parts: 2));
        Send(FrameType.Motion, Motion(Car(Number(1, 1)), timestamp: 2, part: 1, parts: 2));
        Assert.Empty(Messages("force-every-frame"));

        Send(FrameType.Motion, Motion(Car(Number(0, 1)), timestamp: 3, part: 1, parts: 2));
        Send(FrameType.Motion, Motion(Car(Number(0, 1)), timestamp: 3, part: 0, parts: 2));
        Assert.Single(Messages("force-every-frame"));
    }

    [Fact]
    public void Pause_and_control_state_show_on_the_object()
    {
        Declare(("session.paused", ChannelType.Boolean), ("session.inControl", ChannelType.Boolean));
        (bool, bool) State()
        {
            var car = _tracker.Snapshot().Sessions[0].Objects[0];
            return (car.Paused, car.NotInControl);
        }
        Assert.Equal((false, false), State());

        Send(FrameType.Motion, Motion(Car(new ChannelValue { Id = 0, Boolean = true }, new ChannelValue { Id = 1, Boolean = false })));
        Assert.Equal((true, true), State());

        Send(FrameType.Motion, Motion(Car(new ChannelValue { Id = 0, Boolean = false }, new ChannelValue { Id = 1, Boolean = true }), timestamp: 2));
        Assert.Equal((false, false), State());
    }
}
