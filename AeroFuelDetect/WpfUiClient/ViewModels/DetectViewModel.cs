using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using AeroFuelWpf.IpcClient;
using AeroFuelWpf.Models;
using AeroFuelWpf.Common;

namespace AeroFuelWpf.ViewModels;

public sealed class DetectViewModel : BaseViewModel
{
    private readonly PipeIpcClient _ipcClient;
    private double _pressure;
    private double _temperature;
    private string _status = "Disconnected";

    public double Pressure { get => _pressure; private set { _pressure = value; OnPropertyChanged(); } }
    public double Temperature { get => _temperature; private set { _temperature = value; OnPropertyChanged(); } }
    public string Status { get => _status; private set { _status = value; OnPropertyChanged(); } }
    public ObservableCollection<DetectDataModel> Samples { get; } = new();
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand ResetCommand { get; }

    public DetectViewModel(PipeIpcClient ipcClient)
    {
        _ipcClient = ipcClient;
        _ipcClient.OnRealTimeDataReceived += OnDataIn;
        StartCommand = new RelayCommand(async () => await _ipcClient.SendCommandAsync(1, new { }));
        StopCommand = new RelayCommand(async () => await _ipcClient.SendCommandAsync(2, new { }));
        ResetCommand = new RelayCommand(async () => await _ipcClient.SendCommandAsync(3, new { }));
    }

    private void OnDataIn(DetectDataModel data)
    {
        Application.Current.Dispatcher.BeginInvoke(() => {
            Pressure = data.Pressure;
            Temperature = data.Temperature;
            Status = data.IsAlarm ? data.AlarmInfo : "Running";
            Samples.Add(data);
            while (Samples.Count > 2000) Samples.RemoveAt(0);
        });
    }
}
