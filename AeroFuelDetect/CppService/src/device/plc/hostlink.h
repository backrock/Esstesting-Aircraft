#pragma once
// ============================================================================
// 欧姆龙 Host Link 主站（CP1H / CP1L / CJ / CS 系列）
// ----------------------------------------------------------------------------
// 这是本项目与燃烧台 PLC 通信的唯一协议实现，只走串口（COM 口），
// 上层（command_router / fuel_device）拿到的是"DM 地址 + 字数组"，
// 不关心帧长什么样；帧的拼装、FCS 校验、超时重试全部在本文件内完成。
//
// 数据流：
//   WPF 动作名 -> plc::ActionMap -> command_router -> HostLink::FinsWrite/ReadDM
//   -> SerialPort 写 ASCII 帧 -> 读 227 字符应答 -> ParseFinsResponse 拆出字
//   -> 回填 snapshot 的 DM 镜像 -> CoreBridge 推给界面
//
// 重要约定（现场返工多次才定下来的）：
//   1) 报文里的 "0014" / "001F" 这类 4 位 HEX 是"指令（DM 字地址）"，
//      不叫"地址"，日志与文档里统一按 16 进制书写。
//   2) 一条指令只承担一个语义、只写一个值；禁止一帧里塞两种动作，
//      否则同一条指令会让 PLC 处理两种语义（重发已全局关闭，这条规则仍然必须守）。
//   3) 帧格式是 FINS/FA，不是 C 模式 RR/WD，抄旧工程 AForm4.cs 的 OMRONPLC()。
// ============================================================================
// Omron Host Link master for CP1H / CP1L / CJ / CS.
//
// TWO framing modes are implemented:
//
//   ProtoMode::FinsFa  (default) -- the framing the ORIGINAL bench software uses,
//   verified byte-for-byte against D:\temp\WindowsApplication1_可编译工程
//   (AForm4.cs OMRONPLC(), Module1.cs). NOT the plain C-mode RR/WD command set.
//
//     read  : '@' + '00' + 'FA' + "0000000000" + '1' + "01" + '82' + addr(4) + count(6) + FCS + '*' + CR
//     write : '@' + '00' + 'FA' + "0000000000" + '1' + "02" + '82' + addr(4) + count(6) + data(4*N) + FCS + '*' + CR
//
//     addr  : 4 HEX digits of the DM word address (D0110 -> "006E", D0014 -> "0014")
//     count : 6 HEX digits of the word count ("000001", "000008", "000032")
//     data  : 4 HEX digits per word
//     FCS   : XOR of every ASCII char of the frame BEFORE the FCS field, 2 HEX digits, upper case
//
//     Reference read frame (DM0000, 50 words) is exactly:
//         @00FA0000000000101820000000032 + FCS + * + CR      (FCS = 7C)
//     Reference write frame (D0014 <- 0001) is exactly:
//         @00FA00000000001028200140000010001 + FCS + * + CR
//
//     Valid read response is 227 chars:
//         '@' + 22 char header/end code + 50 words * 4 chars + FCS(2) + '*' + CR
//         -> words start at index 23 (1-based position 24), hex, 4 chars each.
//
//   ProtoMode::CMode -- plain C-mode ASCII (RD/WD/RR/...). Kept only for other
//   benches; not what this aircraft rig speaks.
#include <string>
#include <vector>
#include <mutex>
#include <functional>
#include "serial/serial_port.h"

namespace omron {

enum class ProtoMode { FinsFa, CMode };

// Address text formatting used in the frame. hex = 4 hex digits (verified: "006E").
// bcd is kept only for other rigs; the aircraft bench is unambiguously hex
// ("006E" cannot be BCD, and the response words are parsed with Convert.ToInt32(x,16)).
enum class AddrEncoding { Hex, Bcd };

struct HostLinkConfig {
    platform::SerialConfig serial;       // 串口号 / 波特率 / 数据位 / 校验 / 停止位
    ProtoMode mode = ProtoMode::FinsFa;  // 本项目固定 FA 帧
    int unit = 0;                        // 帧头里的 "00"（单元号，现场未改过）
    AddrEncoding encoding = AddrEncoding::Hex; // 本项目固定 HEX（"006E"）
    int responseTimeoutMs = 600;         // 单帧应答超时，现场 600ms 够用
    int retries = 0;                     // 已废弃：读写一律单次，失败只报错、不重发（保留字段仅为兼容 serial.json）
    int maxWordsPerRead = 50;            // 一帧最多 50 字（一个 227 字符应答装得下）
};

// 协议常量：本台架固定值，写死在代码里，不再出现在 serial.json。
// 帧头因此恒为 "@00FA"；地址恒为 4 位十六进制文本（006E）；帧语法恒为 FINS/FA。
// BCD / C 模式的分支保留在 hostlink.cpp 里备用，但本工程不配置它们。
constexpr int kPlcUnit = 0;
constexpr ProtoMode kPlcMode = ProtoMode::FinsFa;
constexpr AddrEncoding kPlcEncoding = AddrEncoding::Hex;

// 一次读/写的结果。ok=false 时看 message（中文原因）判断是超时、坏帧还是 PLC 返回错误码。
struct HostLinkResult {
    bool ok = false;      // 本次通信是否成功（含 PLC 返回 0000 正常结束码）
    bool timedOut = false; // true = 没在 responseTimeoutMs 内收到任何应答
    std::string tx;       // 实际发出的 ASCII 帧（日志/排查用）
    std::string rx;       // 实际收到的 ASCII 帧（可能为空）
    std::string endCode;  // "0000" = 正常（FINS），"00" = 正常（C 模式）
    std::string message;  // 给人看的中文说明
};

// FCS: XOR of every byte from '@' up to (excluding) the FCS field, low 8 bits.
std::string ComputeFcs(const std::string& bodyWithoutFcs);

// Host Link FINS ("FA") frame builders -- the ones this rig actually uses.
std::string BuildFinsReadFrame(int unit, unsigned int dmAddr, unsigned int count);
// Same frame, but with an explicit FINS memory area code, so the probe can read
// outside DM: "B0" = CIO word (where the built-in analog inputs live), "82" = DM.
std::string BuildFinsReadFrameArea(int unit, const std::string& areaCode, unsigned int addr,
                                   unsigned int count);
extern const char* const kAreaDm;    // "82"
extern const char* const kAreaCio;   // "B0"
std::string BuildFinsWriteFrame(int unit, unsigned int dmAddr, const std::vector<unsigned int>& words);

// 协议层硬边界（与业务白名单分开）：DM 0..32767、单帧 1..8 字、
// 起始地址+字数不得越过 0x8000、每个字 0..65535。超范围返回 false + 原因。
bool ValidateDmWrite(unsigned int dmAddr, const std::vector<unsigned int>& words, std::string& why);

// Offline parser for FINS/FA responses: validates framing + FCS, extracts end code
// and data words. Used by HostLink and by the built-in selftest.
bool ParseFinsResponse(const std::string& rx, std::vector<unsigned int>& words,
                       std::string& endCode, std::string& message);

// C-mode frame builder (other rigs only).
std::string BuildFrame(int unit, const std::string& command, const std::string& params);

// Hex/Bcd word and address formatting helpers.
std::string FormatAddress(unsigned int addr, AddrEncoding enc);
std::string FormatWord(unsigned int value);   // always 4 hex digits
std::string FormatCount6(unsigned int count); // always 6 hex digits
bool ParseWord(const std::string& text, unsigned int& out);

// Human readable meaning for Host Link / FINS end codes.
std::string EndCodeText(const std::string& code);

// Offline parser for C-mode responses (kept for compatibility/selftest).
bool ParseResponseFrame(const std::string& rx, const std::string& expectCmd,
                        HostLinkResult& res, std::vector<unsigned int>& words);

// Host Link 主站对象：一个实例 = 一个物理串口 + 一把互斥锁（mu_）。
// 所有公开方法都可以从不同线程调用，内部串行化，保证同一时刻只有一帧在线上，
// 不会出现"上一条写还没回、下一条写就插进去"导致 PLC 回错帧的情况。
// 注意：对象本身不排队，忙的时候调用方会阻塞在 mu_ 上，所以上层（command_router）
// 必须自己做"设备忙就不下发"的判定，不能靠这里排队。
class HostLink {
public:
    bool Open(const HostLinkConfig& cfg, std::string& err);
    void Close();
    bool IsOpen() const { return serial_.IsOpen(); }
    const HostLinkConfig& Config() const { return cfg_; }

    // DM area read/write. The framing is chosen by HostLinkConfig::mode.
    HostLinkResult ReadDM(unsigned int startAddr, unsigned int count);
    HostLinkResult WriteDM(unsigned int startAddr, const std::vector<unsigned int>& words);

    // FINS/FA specific entry points (always FA framing, whatever cfg_.mode says).
    HostLinkResult FinsRead(unsigned int startAddr, unsigned int count);
    // Read any FINS word area ("B0" CIO, "82" DM, "B1" WR ...).
    HostLinkResult FinsReadArea(const std::string& areaCode, unsigned int startAddr, unsigned int count);
    HostLinkResult FinsWrite(unsigned int startAddr, const std::vector<unsigned int>& words);

    // C-mode area reads (other rigs).
    HostLinkResult ReadArea(const std::string& cmd, unsigned int startAddr, unsigned int count);

    HostLinkResult ReadStatus();
    HostLinkResult ReadFault();
    HostLinkResult Execute(const std::string& command, const std::string& params,
                           unsigned int expectedWords, bool expectNoData);

    const std::vector<unsigned int>& LastWords() const { return lastWords_; }

    void SetTraceCallback(std::function<void(const std::string&)> cb) { trace_ = std::move(cb); }
    void SetTraceEnabled(bool on) { traceEnabled_ = on; }

private:
    bool SendAndReceive(const std::string& frame, std::string& rx, HostLinkResult& res);
    bool ParseResponse(const std::string& rx, const std::string& expectCmd, HostLinkResult& res);

    platform::SerialPort serial_;
    HostLinkConfig cfg_;
    std::mutex mu_;
    std::vector<unsigned int> lastWords_;
    std::function<void(const std::string&)> trace_;
    bool traceEnabled_ = true;
    int okCount_ = 0;
    int errCount_ = 0;
    // 少字应答的日志限流：不重发，只留痕，1 秒最多一条。
    long long lastShortFrameWarnMs_ = 0;
};

} // namespace omron
