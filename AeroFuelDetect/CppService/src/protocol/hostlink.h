#pragma once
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
#include "platform/serial_port.h"

namespace omron {

enum class ProtoMode { FinsFa, CMode };

// Address text formatting used in the frame. hex = 4 hex digits (verified: "006E").
// bcd is kept only for other rigs; the aircraft bench is unambiguously hex
// ("006E" cannot be BCD, and the response words are parsed with Convert.ToInt32(x,16)).
enum class AddrEncoding { Hex, Bcd };

struct HostLinkConfig {
    platform::SerialConfig serial;
    ProtoMode mode = ProtoMode::FinsFa;
    int unit = 0;                         // "00" in the frames above
    AddrEncoding encoding = AddrEncoding::Hex;
    int responseTimeoutMs = 600;
    int retries = 2;
    int maxWordsPerRead = 50;             // one 227-char response carries 50 words
};

struct HostLinkResult {
    bool ok = false;
    bool timedOut = false;
    std::string tx;          // raw ASCII frame sent
    std::string rx;          // raw ASCII frame received
    std::string endCode;     // "0000" = normal (FINS), "00" = normal (C-mode)
    std::string message;     // human readable status / error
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
};

} // namespace omron
