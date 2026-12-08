namespace WpfAppUI.ViewModels
{
    /// <summary>
    /// 旧 Form1B 的 10 项基本信息。只驻留内存，不写 IniSetting.ini；
    /// 生成报告时由 ReportService 作为参数传给 make_report.ps1。
    /// </summary>
    public class BasicInfo
    {
        public string SampleName { get; set; } = "";
        public string SpecModel { get; set; } = "";
        public string TestBasis { get; set; } = "";
        public string DeviceNo { get; set; } = "";
        public string ReportNo { get; set; } = "";
        public string FuelType { get; set; } = "";
        public string AmbientTemp { get; set; } = "";
        public string AmbientHumidity { get; set; } = "";
        public string TestDate { get; set; } = "";
        public string FireMinutes { get; set; } = "";
    }
}
