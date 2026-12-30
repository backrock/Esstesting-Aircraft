using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WpfAppUI.Model
{
    /// <summary>
    /// 旧 Form1B 的 10 项基本信息。现场手填后点“保存”写回 IniSetting.ini
    /// （键 SCANSHUC1..10，语义按旧 Form1B.cs），下次启动自动带入；
    /// 生成报告时由 ReportService 填进 检测报告.xlsx 的基本信息区（键名沿用 SCANSHUC1..10）。
    /// </summary>
    public class BasicInfoModel : INotifyPropertyChanged
    {
        private string _sampleName = "";
        private string _specModel = "";
        private string _testBasis = "";
        private string _deviceNo = "";
        private string _reportNo = "";
        private string _fuelType = "";
        private string _ambientTemp = "";
        private string _ambientHumidity = "";
        private string _testDate = "";
        /// <summary>操作员姓名（2026-12-24 新增，落 ini 的 SCANSHUC41，只进试验列表与记录，不进报告模板）。</summary>
        private string _operator = "";

        public string SampleName { get => _sampleName; set => Set(ref _sampleName, value); }
        public string SpecModel { get => _specModel; set => Set(ref _specModel, value); }
        public string TestBasis { get => _testBasis; set => Set(ref _testBasis, value); }
        public string DeviceNo { get => _deviceNo; set => Set(ref _deviceNo, value); }
        public string ReportNo { get => _reportNo; set => Set(ref _reportNo, value); }
        public string FuelType { get => _fuelType; set => Set(ref _fuelType, value); }
        public string AmbientTemp { get => _ambientTemp; set => Set(ref _ambientTemp, value); }
        public string AmbientHumidity { get => _ambientHumidity; set => Set(ref _ambientHumidity, value); }
        public string TestDate { get => _testDate; set => Set(ref _testDate, value); }
        public string Operator { get => _operator; set => Set(ref _operator, value); }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set(ref string field, string value, [CallerMemberName] string? name = null)
        {
            value ??= "";
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
