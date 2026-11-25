using System.Text;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Hardware;

namespace MRF.Weighment.Tests.Hardware;

public class ParsingAndStabilityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 5, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Splitter_handles_frames_split_across_reads_and_strips_control_characters()
    {
        var splitter = new FrameSplitter("\\r\\n");
        Assert.Empty(splitter.Push("\u0002ST,GS,+00"u8));
        var frames = splitter.Push("12340.0kg\r\nUS,GS,+0012"u8).ToList();
        Assert.Equal(["ST,GS,+0012340.0kg"], frames);
        Assert.Equal(["US,GS,+0012350.0kg"], splitter.Push("350.0kg\r\n"u8));
    }

    [Fact]
    public void Splitter_supports_etx_terminator_and_drops_oversized_garbage()
    {
        var splitter = new FrameSplitter("\\x03");
        Assert.Equal(["  123"[2..]], splitter.Push(Encoding.Latin1.GetBytes("\u0002  123\u0003")));

        var garbage = new byte[FrameSplitter.MaxFrameLength + 10];
        Array.Fill(garbage, (byte)'x');
        Assert.Empty(splitter.Push(garbage));
        Assert.Equal(["456"], splitter.Push(Encoding.Latin1.GetBytes("456\u0003")));
    }

    [Theory]
    [InlineData("ST,GS,+0024560.0kg", 24560.0, true)]
    [InlineData("US,GS,+0001230.0kg", 1230.0, false)]
    [InlineData("ST,GS,-0000020.0kg", -20.0, true)]
    public void Default_parser_reads_simulator_frames(string frame, double kg, bool stable)
    {
        var parser = new RegexFrameParser(new FrameParserSettings());
        Assert.True(parser.TryParse(frame, out var reading));
        Assert.Equal((decimal)kg, reading.Kilograms);
        Assert.Equal(stable, reading.IndicatorStable);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("ST,GS,+abc kg")]
    public void Unrecognised_frames_are_rejected(string frame)
    {
        Assert.False(new RegexFrameParser(new FrameParserSettings()).TryParse(frame, out _));
    }

    [Fact]
    public void Parser_is_configurable_for_other_formats()
    {
        // e.g. an indicator sending "W  12.345 t M" with M = motion, S = stable.
        var settings = new FrameParserSettings
        {
            Pattern = @"^W\s+(?<weight>\d+\.\d+)\s+t\s+(?<status>[MS])$",
            StableStatusValues = ["S"],
            Unit = WeightUnitOnWire.Tonne,
        };
        var parser = new RegexFrameParser(settings);

        Assert.True(parser.TryParse("W  12.345 t S", out var stable));
        Assert.Equal(12_345m, stable.Kilograms);
        Assert.True(stable.IndicatorStable);
        Assert.True(parser.TryParse("W   0.020 t M", out var moving));
        Assert.Equal(20m, moving.Kilograms);
        Assert.False(moving.IndicatorStable);
    }

    [Fact]
    public void Implied_decimals_and_gram_units_are_converted_exactly()
    {
        var implied = new RegexFrameParser(new FrameParserSettings { Pattern = @"^(?<weight>\d+)$", ImpliedDecimals = 2 });
        Assert.True(implied.TryParse("1234567", out var a));
        Assert.Equal(12_345.67m, a.Kilograms);
        Assert.Null(a.IndicatorStable);

        var grams = new RegexFrameParser(new FrameParserSettings { Pattern = @"^(?<weight>\d+)g$", Unit = WeightUnitOnWire.Gram });
        Assert.True(grams.TryParse("24560125g", out var b));
        Assert.Equal(24_560.125m, b.Kilograms);
    }

    [Fact]
    public void Pattern_without_weight_group_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new RegexFrameParser(new FrameParserSettings { Pattern = @"\d+" }));
    }

    private static bool Feed(StabilityDetector detector, decimal kg, int msAfterStart, bool? flag = null) =>
        detector.Add(new ParsedReading(kg, flag), T0.AddMilliseconds(msAfterStart));

    [Fact]
    public void Software_stability_needs_a_full_window_within_threshold()
    {
        var detector = new StabilityDetector(new StabilitySettings { ThresholdKg = 20, WindowMilliseconds = 2000, MinimumSamples = 4 });

        // A burst of identical readings is not enough: they must span most of the window.
        Assert.False(Feed(detector, 10_000, 0));
        Assert.False(Feed(detector, 10_000, 100));
        Assert.False(Feed(detector, 10_010, 200));
        Assert.False(Feed(detector, 10_000, 300));

        Assert.False(Feed(detector, 10_010, 1000));
        Assert.True(Feed(detector, 10_000, 1600));
        Assert.True(Feed(detector, 10_020, 2000));

        // A swing beyond the threshold makes it unstable until the old readings leave the
        // window AND the new readings span most of a window again.
        Assert.False(Feed(detector, 10_100, 2200));
        Assert.False(Feed(detector, 10_100, 3000));
        Assert.False(Feed(detector, 10_100, 3600)); // 10,000 kg readings still in window
        Assert.False(Feed(detector, 10_100, 4000));
        Assert.False(Feed(detector, 10_100, 4300)); // only 1.3 s of settled readings
        Assert.True(Feed(detector, 10_100, 4800));
    }

    [Fact]
    public void Indicator_flag_and_combined_modes()
    {
        var flagOnly = new StabilityDetector(new StabilitySettings { Source = StabilitySource.IndicatorFlag });
        Assert.True(Feed(flagOnly, 5_000, 0, flag: true));
        Assert.False(Feed(flagOnly, 5_000, 10, flag: false));
        Assert.False(Feed(flagOnly, 5_000, 20, flag: null));

        var both = new StabilityDetector(new StabilitySettings { Source = StabilitySource.Both, WindowMilliseconds = 1000, MinimumSamples = 2 });
        Assert.False(Feed(both, 5_000, 0, flag: true));
        Assert.False(Feed(both, 5_000, 900, flag: false)); // software stable, indicator says motion
        Assert.True(Feed(both, 5_000, 1000, flag: true));
    }

    [Fact]
    public void Simulator_converges_quantized_to_division_and_reports_stable()
    {
        var sim = new SimulatedWeighbridge(new Random(42)) { DivisionKilograms = 10m, TargetKilograms = 24_563m };
        var parser = new RegexFrameParser(new FrameParserSettings());
        ParsedReading last = default;
        for (var i = 0; i < 40; i++)
        {
            Assert.True(parser.TryParse(sim.NextFrame(), out last));
        }

        Assert.Equal(24_560m, last.Kilograms);
        Assert.True(last.IndicatorStable);

        sim.TargetKilograms = 0;
        Assert.True(parser.TryParse(sim.NextFrame(), out var moving));
        Assert.False(moving.IndicatorStable);
    }

    [Fact]
    public void Hardware_settings_validation()
    {
        static IReadOnlyList<string> Codes(HardwareSettings hw) =>
            ConfigurationValidator.Validate(
                ClientConfigurationProfile.CreateDefault(Guid.CreateVersion7()).WithDefaults(new ConfigurationSections { Hardware = hw }).ResolveFor(Guid.Empty),
                new SiteValidationContext(Guid.Empty, "S", 1)).Select(i => i.Code).ToList();

        Assert.Empty(Codes(new HardwareSettings()));
        Assert.Empty(Codes(new HardwareSettings { Connection = IndicatorConnection.Simulator }));

        var serial = Codes(new HardwareSettings { Connection = IndicatorConnection.Serial, Serial = new SerialSettings { PortName = "LPT1", BaudRate = 9601, DataBits = 9 } });
        Assert.Contains("hardware.serial_port", serial);
        Assert.Contains("hardware.baud_rate", serial);
        Assert.Contains("hardware.data_bits", serial);

        var tcp = Codes(new HardwareSettings { Connection = IndicatorConnection.Tcp, Tcp = new TcpSettings { Host = "", Port = 70000 } });
        Assert.Contains("hardware.tcp_host", tcp);
        Assert.Contains("hardware.tcp_port", tcp);

        var parser = Codes(new HardwareSettings
        {
            Connection = IndicatorConnection.Simulator,
            Parser = new FrameParserSettings { Pattern = @"(?<value>\d+)" },
            Stability = new StabilitySettings { Source = StabilitySource.IndicatorFlag },
        });
        Assert.Contains("hardware.parser_weight_group", parser);
        Assert.Contains("hardware.stability_flag", parser);

        Assert.Contains("hardware.parser_pattern", Codes(new HardwareSettings { Connection = IndicatorConnection.Simulator, Parser = new FrameParserSettings { Pattern = "(?<weight>[" } }));
    }

    [Fact]
    public void Hardware_settings_round_trip_through_configuration_json()
    {
        var profile = ClientConfigurationProfile.CreateDefault(Guid.CreateVersion7()).WithDefaults(new ConfigurationSections
        {
            Hardware = new HardwareSettings
            {
                Connection = IndicatorConnection.Tcp,
                Tcp = new TcpSettings { Host = "192.168.1.50", Port = 4001 },
                Parser = new FrameParserSettings { Pattern = @"^(?<weight>\d+)$", ImpliedDecimals = 1, StableStatusValues = ["S", "ST"] },
            },
        });

        var json = ConfigurationJson.Serialize(profile);
        var restored = ConfigurationJson.Deserialize(json);
        Assert.Equal(json, ConfigurationJson.Serialize(restored));
        Assert.Equal("192.168.1.50", restored.Defaults.Hardware.Tcp.Host);
        Assert.Contains("\"connection\": \"Tcp\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Older_configuration_without_hardware_section_still_loads()
    {
        var json = """{ "schemaVersion": 1, "clientId": "0190a0b0-0000-7000-8000-000000000000", "defaults": { "general": {} } }""";
        Assert.Equal(IndicatorConnection.None, ConfigurationJson.Deserialize(json).Defaults.Hardware.Connection);
    }
}
