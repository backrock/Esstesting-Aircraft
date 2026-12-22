$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Rt {
    [DllImport("kernel32", CharSet=CharSet.Unicode)] public static extern IntPtr LoadLibraryW(string p);
    [DllImport("kernel32")] public static extern IntPtr GetProcAddress(IntPtr h, string n);
    public delegate int StartFn(IntPtr cfg);
    public delegate long SubmitFn(IntPtr act, IntPtr args);
    public delegate int TakeFn(uint token, byte[] buf, int cap);
    public delegate int AbandonFn(uint token);
    public delegate void StopFn();
    public delegate IntPtr LastErrFn();
    public static IntPtr H;
    public static IntPtr GP(string n) { return GetProcAddress(H, n); }
    public static StartFn  GetStart()  { return (StartFn)Marshal.GetDelegateForFunctionPointer(GP("Core_Start"), typeof(StartFn)); }
    public static StopFn   GetStop()   { return (StopFn)Marshal.GetDelegateForFunctionPointer(GP("Core_Stop"), typeof(StopFn)); }
    public static SubmitFn GetSubmit() { return (SubmitFn)Marshal.GetDelegateForFunctionPointer(GP("Core_Submit"), typeof(SubmitFn)); }
    public static TakeFn   GetTake()   { return (TakeFn)Marshal.GetDelegateForFunctionPointer(GP("Core_TakeResult"), typeof(TakeFn)); }
    public static AbandonFn GetAbandon(){ return (AbandonFn)Marshal.GetDelegateForFunctionPointer(GP("Core_AbandonResult"), typeof(AbandonFn)); }
    public static LastErrFn GetLastErr(){ return (LastErrFn)Marshal.GetDelegateForFunctionPointer(GP("Core_LastError"), typeof(LastErrFn)); }
    public static IntPtr A(string s) { return Marshal.StringToHGlobalAnsi(s); }
}
'@

$dll = Join-Path (Get-Location) 'CommonLib.dll'
[Rt]::H = [Rt]::LoadLibraryW($dll)
if ([Rt]::H -eq [IntPtr]::Zero) { 'LOAD FAILED'; exit 1 }

$coreStart  = [Rt]::GetStart()
$coreStop   = [Rt]::GetStop()
$coreSubmit = [Rt]::GetSubmit()
$coreTake   = [Rt]::GetTake()
$coreAband  = [Rt]::GetAbandon()
$lastErr    = [Rt]::GetLastErr()

function LastErrText { [Marshal]::PtrToStringAnsi($lastErr.Invoke()) }

$rc = $coreStart.Invoke([Rt]::A(''))
"start rc=$rc"
if ($rc -ne 0) { "lastError=" + (LastErrText); exit 1 }

function TrySubmit([string]$act, [string]$argJson) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $tok = $coreSubmit.Invoke([Rt]::A($act), [Rt]::A($argJson))
    $submitMs = $sw.ElapsedMilliseconds
    if ($tok -eq 0) { return "SUBMIT REJECTED act=$act err=" + (LastErrText) }
    $buf = New-Object byte[] 8192
    $sw2 = [Diagnostics.Stopwatch]::StartNew()
    $res = -1; $json = ''
    while ($sw2.ElapsedMilliseconds -lt 3000) {
        $res = $coreTake.Invoke([uint32]$tok, $buf, $buf.Length)
        if ($res -ne 1) { break }
        Start-Sleep -Milliseconds 20
    }
    if ($res -eq 0) {
        $n = [Array]::IndexOf($buf, [byte]0); if ($n -lt 0) { $n = $buf.Length }
        $json = [Text.Encoding]::UTF8.GetString($buf, 0, $n)
    }
    return ("act=$act token=$tok submitMs=$submitMs waitMs=" + $sw2.ElapsedMilliseconds + " takeRc=$res json=" + $json)
}

"---- local action ----"
TrySubmit 'RESET' '{}'
"---- word action (simulate write) ----"
TrySubmit 'OUT1_ON' '{}'
"---- batch action ----"
TrySubmit 'SEND_POSITION' '{"values":["3025","2645","2073","1451","345","737","1800","0"]}'
"---- abandon then late write ----"
$tok2 = $coreSubmit.Invoke([Rt]::A('OUT1_OFF'), [Rt]::A('{}'))
"abandon token=$tok2 rc=" + $coreAband.Invoke([uint32]$tok2)
$buf2 = New-Object byte[] 4096
"take after abandon rc=" + $coreTake.Invoke([uint32]$tok2, $buf2, $buf2.Length) + " (2 = 已失效，期望)"
Start-Sleep -Milliseconds 600

$coreStop.Invoke()
'stopped'
