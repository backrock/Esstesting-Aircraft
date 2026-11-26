namespace AeroFuelWpf.Models;

public sealed class DetectDataModel
{
    public long Timestamp { get; set; }
    public double Pressure { get; set; }
    public double Temperature { get; set; }
    public bool IsAlarm { get; set; }
    public string AlarmInfo { get; set; } = string.Empty;
}
