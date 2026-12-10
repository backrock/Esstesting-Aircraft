// config/serial_section.cpp — 串口段解析实现，见 config/serial_section.h。
#include "config/serial_section.h"

#include <cctype>

namespace config {

platform::SerialConfig ParseSerialSection(const jsonx::Value& v, const std::string& defaultPort) {
    platform::SerialConfig sc;
    sc.port = v.has("port") ? v.get("port").asString() : defaultPort;
    sc.baud = static_cast<int>(v.get("baud").asInt(9600));
    sc.dataBits = static_cast<int>(v.get("data_bits").asInt(7));
    const std::string parity = v.get("parity").asString("E");
    sc.parity = parity.empty() ? 'E'
                               : static_cast<char>(std::toupper(static_cast<unsigned char>(parity[0])));
    sc.stopBits = static_cast<int>(v.get("stop_bits").asInt(2));
    sc.readTimeoutMs = static_cast<int>(v.get("timeout_ms").asInt(600));
    sc.writeTimeoutMs = static_cast<int>(v.get("write_timeout_ms").asInt(500));
    return sc;
}

} // namespace config
