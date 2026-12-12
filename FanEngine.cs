using System.Text.Json;
using System.Text.Json.Serialization;
using LibreHardwareMonitor.Hardware;

namespace NativeFan;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FanMode
{
    BiosAuto,
    Fixed,
    Curve
}

public sealed class FanChannelConfig
{
    public string ControlId { get; set; } = "";
    public string CustomName { get; set; } = "";
    public string LinkedRpmId { get; set; } = "";
    public FanMode Mode { get; set; } = FanMode.BiosAuto;
    public int FixedPercent { get; set; } = 30;
    public string TempSensorId { get; set; } = "";
    public int MinTemp { get; set; } = 40;
    public int MaxTemp { get; set; } = 75;
    public int MinPercent { get; set; } = 20;
    public int MaxPercent { get; set; } = 85;
    public float HysteresisC { get; set; } = 2.0f;
}

public sealed class AppConfig
{
    public int PollIntervalMs { get; set; } = 1500;
    public bool StartMinimized { get; set; } = false;
    public bool HideUnusedFans { get; set; } = true;
    public Dictionary<string, FanChannelConfig> Channels { get; set; } = new();
}

public sealed record SensorEntry(string Id, string DisplayName, ISensor Sensor)
{
    public override string ToString() => DisplayName;
}

public sealed class ControlChannel
{
    public required string Id { get; init; }
    public required string DefaultName { get; init; }
    public required string ChipName { get; init; }
    public required ISensor Sensor { get; set; }
    public float? LastAppliedPercent { get; set; }
    public float? EffectiveTemp { get; set; }
    public bool WasManuallyControlled { get; set; }
}

public sealed class FanEngine : IDisposable
{
    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);
        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (IHardware sub in hardware.SubHardware)
                sub.Accept(this);
        }
        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }

    private readonly UpdateVisitor _visitor = new();
    private Computer _computer;
    private bool _disposed;

    public string BoardName { get; private set; } = "Unknown Board";
    public string SuperIoName { get; private set; } = "None detected";
    public List<ControlChannel> Controls { get; } = new();
    public List<SensorEntry> RpmSensors { get; } = new();
    public List<SensorEntry> TempSensors { get; } = new();
    public AppConfig Config { get; private set; } = new();
    public string ConfigPath { get; }

    public FanEngine()
    {
        ConfigPath = Path.Combine(AppContext.BaseDirectory, "config.json");
        _computer = CreateComputer();
    }

    private static Computer CreateComputer() => new()
    {
        IsMotherboardEnabled = true,
        IsCpuEnabled = true,
        IsGpuEnabled = true
    };

    public void Initialize()
    {
        LoadConfig();
        _computer.Open();
        _computer.Accept(_visitor);
        DiscoverSensors(preserveExistingChannels: false);
        EnsureChannelConfigs();
    }

    public void ReopenHardware()
    {
        if (_disposed) return;

        try { _computer.Close(); } catch { }

        _computer = CreateComputer();
        _computer.Open();
        _computer.Accept(_visitor);
        DiscoverSensors(preserveExistingChannels: true);
        InvalidateAppliedState();
    }

    public void InvalidateAppliedState()
    {
        foreach (ControlChannel ch in Controls)
        {
            ch.LastAppliedPercent = null;
            ch.EffectiveTemp = null;
        }
    }

    public bool HasStaleSensors()
    {
        if (Controls.Count == 0) return false;
        return Controls.All(c => c.Sensor.Value is null || float.IsNaN(c.Sensor.Value.Value));
    }

    private void DiscoverSensors(bool preserveExistingChannels)
    {
        var freshControls = new Dictionary<string, ISensor>(StringComparer.OrdinalIgnoreCase);

        if (!preserveExistingChannels)
            Controls.Clear();

        RpmSensors.Clear();
        TempSensors.Clear();

        foreach (IHardware hw in _computer.Hardware)
        {
            if (hw.HardwareType == HardwareType.Motherboard)
            {
                BoardName = hw.Name;
                CollectMotherboardSensors(hw, preserveExistingChannels, freshControls);
            }
            else if (hw.HardwareType == HardwareType.Cpu ||
                     hw.HardwareType == HardwareType.GpuIntel ||
                     hw.HardwareType == HardwareType.GpuNvidia ||
                     hw.HardwareType == HardwareType.GpuAmd)
            {
                CollectTempSensors(hw);
            }
        }

        if (preserveExistingChannels)
        {
            foreach (ControlChannel ch in Controls)
            {
                if (freshControls.TryGetValue(ch.Id, out ISensor? updated))
                    ch.Sensor = updated;
            }
        }
    }

    private void CollectMotherboardSensors(
        IHardware hw,
        bool preserveExistingChannels,
        Dictionary<string, ISensor> freshControls)
    {
        foreach (IHardware sub in hw.SubHardware)
        {
            SuperIoName = sub.Name;
            foreach (ISensor s in sub.Sensors)
            {
                string id = s.Identifier.ToString();
                if (s.SensorType == SensorType.Control && s.Control is not null)
                {
                    if (preserveExistingChannels)
                    {
                        freshControls[id] = s;
                    }
                    else
                    {
                        Controls.Add(new ControlChannel
                        {
                            Id = id,
                            DefaultName = s.Name,
                            ChipName = sub.Name,
                            Sensor = s
                        });
                    }
                }
                else if (s.SensorType == SensorType.Fan)
                {
                    RpmSensors.Add(new SensorEntry(id, $"{s.Name} ({sub.Name})", s));
                }
                else if (s.SensorType == SensorType.Temperature)
                {
                    TempSensors.Add(new SensorEntry(id, $"MB: {s.Name}", s));
                }
            }
        }
    }

    private void CollectTempSensors(IHardware hw)
    {
        foreach (ISensor s in hw.Sensors)
        {
            if (s.SensorType == SensorType.Temperature)
            {
                string shortPrefix = hw.HardwareType == HardwareType.Cpu ? "CPU" : "GPU";
                TempSensors.Add(new SensorEntry(s.Identifier.ToString(), $"{shortPrefix}: {s.Name}", s));
            }
        }
        foreach (IHardware sub in hw.SubHardware)
            CollectTempSensors(sub);
    }

    private void EnsureChannelConfigs()
    {
        string defaultTempId = TempSensors.FirstOrDefault(t =>
            t.DisplayName.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
            t.DisplayName.StartsWith("CPU:", StringComparison.OrdinalIgnoreCase))?.Id
            ?? TempSensors.FirstOrDefault()?.Id
            ?? "";

        foreach (ControlChannel ch in Controls)
        {
            if (!Config.Channels.TryGetValue(ch.Id, out FanChannelConfig? cfg))
            {
                string matchedRpm = RpmSensors.FirstOrDefault(r =>
                    r.Sensor.Name.Equals(ch.DefaultName, StringComparison.OrdinalIgnoreCase))?.Id ?? "";

                cfg = new FanChannelConfig
                {
                    ControlId = ch.Id,
                    CustomName = ch.DefaultName,
                    LinkedRpmId = matchedRpm,
                    TempSensorId = defaultTempId,
                    Mode = FanMode.BiosAuto
                };
                Config.Channels[ch.Id] = cfg;
            }
            else if (string.IsNullOrEmpty(cfg.TempSensorId))
            {
                cfg.TempSensorId = defaultTempId;
            }
        }
    }

    public void UpdateAndApply(bool forceReapply = false)
    {
        if (_disposed) return;
        _computer.Accept(_visitor);

        foreach (ControlChannel ch in Controls)
        {
            ApplyChannel(ch, forceReapply);
        }
    }

    public void ApplyChannel(ControlChannel ch, bool forceReapply = false)
    {
        if (_disposed || ch.Sensor.Control is null) return;
        if (!Config.Channels.TryGetValue(ch.Id, out FanChannelConfig? cfg)) return;

        if (cfg.Mode == FanMode.BiosAuto)
        {
            if (ch.WasManuallyControlled)
            {
                ch.Sensor.Control.SetDefault();
                ch.WasManuallyControlled = false;
                ch.LastAppliedPercent = null;
            }
            return;
        }

        float target = cfg.Mode == FanMode.Fixed
            ? cfg.FixedPercent
            : ComputeCurvePercent(ch, cfg);

        float minAllowed = ch.Sensor.Control.MinSoftwareValue;
        float maxAllowed = ch.Sensor.Control.MaxSoftwareValue;
        if (maxAllowed <= minAllowed)
        {
            minAllowed = 0f;
            maxAllowed = 100f;
        }
        target = Math.Clamp(target, minAllowed, maxAllowed);

        float currentHw = ch.Sensor.Value ?? -1f;
        bool drifted = currentHw >= 0 && Math.Abs(currentHw - target) > 3.0f;
        bool changed = ch.LastAppliedPercent is null || Math.Abs(ch.LastAppliedPercent.Value - target) >= 0.5f;

        if (forceReapply || changed || drifted)
        {
            WriteSoftwareForce(ch.Sensor.Control, target, minAllowed, maxAllowed, forceReapply || drifted);
            ch.LastAppliedPercent = target;
            ch.WasManuallyControlled = true;
        }
    }

    private static void WriteSoftwareForce(
        IControl control,
        float target,
        float minAllowed,
        float maxAllowed,
        bool forceHardwareWrite)
    {
        // LibreHardwareMonitorLib ignores SetSoftware(target) if ControlMode is already
        // Software and SoftwareValue equals target. Nudging by 1% forces a real Super I/O
        // register write (manual mode + PWM) without handing control back to BIOS.
        if (forceHardwareWrite &&
            control.ControlMode == ControlMode.Software &&
            Math.Abs(control.SoftwareValue - target) < 0.01f)
        {
            float nudge = (target - 1f >= minAllowed)
                ? target - 1f
                : Math.Min(maxAllowed, target + 1f);

            if (Math.Abs(nudge - target) > 0.01f)
                control.SetSoftware(nudge);
        }

        control.SetSoftware(target);
    }

    private float ComputeCurvePercent(ControlChannel ch, FanChannelConfig cfg)
    {
        SensorEntry? tempEntry = TempSensors.FirstOrDefault(t => t.Id == cfg.TempSensorId);
        if (tempEntry?.Sensor.Value is not float rawTemp)
            return cfg.MaxPercent;

        if (ch.EffectiveTemp is null || rawTemp >= cfg.MaxTemp || Math.Abs(rawTemp - ch.EffectiveTemp.Value) >= cfg.HysteresisC)
        {
            ch.EffectiveTemp = rawTemp;
        }

        float t = ch.EffectiveTemp.Value;
        if (t <= cfg.MinTemp) return cfg.MinPercent;
        if (t >= cfg.MaxTemp || cfg.MaxTemp <= cfg.MinTemp) return cfg.MaxPercent;

        float ratio = (t - cfg.MinTemp) / (cfg.MaxTemp - cfg.MinTemp);
        return cfg.MinPercent + ratio * (cfg.MaxPercent - cfg.MinPercent);
    }

    public float? GetRpmValue(string rpmId) =>
        RpmSensors.FirstOrDefault(r => r.Id == rpmId)?.Sensor.Value;

    public float? GetTempValue(string tempId) =>
        TempSensors.FirstOrDefault(t => t.Id == tempId)?.Sensor.Value;

    public void RestoreAllDefaults()
    {
        if (_disposed) return;
        foreach (ControlChannel ch in Controls)
        {
            try
            {
                if (ch.WasManuallyControlled)
                {
                    ch.Sensor.Control?.SetDefault();
                    ch.WasManuallyControlled = false;
                }
                ch.LastAppliedPercent = null;
            }
            catch { }
        }
    }

    public void SetAllModesToBiosAuto()
    {
        foreach (FanChannelConfig cfg in Config.Channels.Values)
            cfg.Mode = FanMode.BiosAuto;
        RestoreAllDefaults();
    }

    public void LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                Config = JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
            }
        }
        catch
        {
            Config = new AppConfig();
        }
    }

    public void SaveConfig()
    {
        string json = JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ConfigPath, json);
    }

    public void Dispose()
    {
        if (_disposed) return;
        RestoreAllDefaults();
        _disposed = true;
        try { _computer.Close(); } catch { }
    }
}