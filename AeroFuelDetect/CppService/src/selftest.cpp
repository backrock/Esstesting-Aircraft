#include "selftest.h"
#include <windows.h>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <iostream>
#include <mutex>
#include <thread>
#include "auto/flow_loader.h"
#include "business/action_map.h"
#include "business/detect_flow.h"
#include "config/config_bundle.h"
#include "device/fuel_device.h"
#include "device/modbus_hub.h"
#include "platform/modbus_loopslave.h"
#include "protocol/hostlink.h"
#include "protocol/modbus_rtu.h"
#include "util/fileio.h"
#include "util/json_min.h"

namespace {

int g_fail = 0;
int g_total = 0;

void Check(bool cond, const std::string& name, const std::string& detail = "") {
    ++g_total;
    if (cond) {
        std::cout << "[PASS] " << name << "\n";
    } else {
        ++g_fail;
        std::cout << "[FAIL] " << name;
        if (!detail.empty()) std::cout << "  (" << detail << ")";
        std::cout << "\n";
    }
}

void CheckEq(const std::string& got, const std::string& want, const std::string& name) {
    Check(got == want, name, "got=\"" + got + "\" want=\"" + want + "\"");
}

} // namespace

int RunSelfTest(const std::string& configPath) {
    g_fail = 0;
    g_total = 0;
    std::cout << "=== AeroFuelDetect C++ service self test ===\n";

    // ---- Host Link FCS (verified against the original Host Link command manual)
    CheckEq(omron::ComputeFcs("@00RD00000001"), "57", "FCS of @00RD00000001 = 57");
    CheckEq(omron::ComputeFcs("@00RD001234"), "52", "FCS of @00RD001234 = 52");
    CheckEq(omron::ComputeFcs(""), "00", "FCS of empty body = 00");

    // ---- Frame building
    const std::string f1 = omron::BuildFrame(0, "RD", "00000001");
    CheckEq(f1, "@00RD0000000157*\r", "BuildFrame RD D0000 count 1");
    Check(f1.back() == '\r' && f1[f1.size() - 2] == '*', "frame ends with '*'+CR");

    const std::string f2 = omron::BuildFrame(2, "WD", "00140001");
    Check(f2.size() == 17, "WD frame length = 17 chars", "len=" + std::to_string(f2.size()));
    CheckEq(f2.substr(1, 2), "02", "unit number 2 encoded in frame");
    CheckEq(f2.substr(3, 2), "WD", "command WD in frame");

    // ---- Response parsing (success)
    {
        std::string body = "@00RD00" + std::string("00010002");
        const std::string fcs = omron::ComputeFcs(body);
        const std::string rx = body + fcs + "*\r";
        omron::HostLinkResult res;
        std::vector<unsigned int> words;
        const bool ok = omron::ParseResponseFrame(rx, "RD", res, words);
        Check(ok, "ParseResponse success frame", res.message);
        Check(words.size() == 2, "ParseResponse word count = 2");
        Check(words.size() == 2 && words[0] == 0x0001 && words[1] == 0x0002, "ParseResponse word values");
        CheckEq(res.endCode, "00", "ParseResponse end code 00");
    }

    // ---- Response parsing (end code 01: write refused in RUN mode)
    {
        std::string body = "@00WD01";
        const std::string rx = body + omron::ComputeFcs(body) + "*\r";
        omron::HostLinkResult res;
        std::vector<unsigned int> words;
        const bool ok = omron::ParseResponseFrame(rx, "WD", res, words);
        Check(!ok, "ParseResponse end code 01 -> not ok");
        CheckEq(res.endCode, "01", "end code 01 decoded");
        Check(res.message.find("RUN mode") != std::string::npos, "end code 01 message mentions RUN mode", res.message);
    }

    // ---- Response parsing (FCS error must be rejected)
    {
        std::string body = "@00RD00" + std::string("0001");
        const std::string rx = body + "00" + "*\r"; // deliberately wrong FCS
        omron::HostLinkResult res;
        std::vector<unsigned int> words;
        const bool ok = omron::ParseResponseFrame(rx, "RD", res, words);
        Check(!ok, "bad FCS rejected", res.message);
    }

    // ---- Address formatting: the "006E" literal can only be hexadecimal
    CheckEq(omron::FormatAddress(110, omron::AddrEncoding::Hex), "006E", "FormatAddress hex 110 = 006E");
    CheckEq(omron::FormatAddress(110, omron::AddrEncoding::Bcd), "0110", "FormatAddress bcd 110 = 0110");
    CheckEq(omron::FormatAddress(20, omron::AddrEncoding::Hex), "0014", "FormatAddress hex 20 = 0014");
    CheckEq(omron::FormatWord(0x0001), "0001", "FormatWord 1");
    CheckEq(omron::FormatCount6(50), "000032", "FormatCount6 50 = 000032");

    unsigned int w = 0;
    Check(omron::ParseWord("00FF", w) && w == 0xFF, "ParseWord 00FF");

    // ---- FINS/FA framing: must match AForm4.cs OMRONPLC() byte for byte
    {
        const std::string rd = omron::BuildFinsReadFrame(0, 0x0000, 50);
        CheckEq(rd, "@00FA0000000000101820000000032" "7C*\r",
                "FINS read DM0000 x50 == AForm4.cs constant + FCS 7C");
        CheckEq(rd.substr(0, 30), "@00FA0000000000101820000000032", "FINS read body == old literal");

        const std::string w14 = omron::BuildFinsWriteFrame(0, 0x0014, {0x0001});
        CheckEq(w14.substr(0, 34), "@00FA00000000001028200140000010001",
                "FINS write D0014=0001 body == AForm4.cs constant");
        const std::string w1f = omron::BuildFinsWriteFrame(0, 0x001F, {0x0001});
        CheckEq(w1f.substr(0, 34), "@00FA000000000010282001F0000010001", "FINS write D001F=0001 (stop)");
        const std::string w96 = omron::BuildFinsWriteFrame(0, 0x0096, {0x0001});
        CheckEq(w96.substr(0, 34), "@00FA00000000001028200960000010001", "FINS write D0096=0001 (temp cal)");
        const std::string w8 = omron::BuildFinsWriteFrame(0, 0x006E, {1, 2, 3, 4, 5, 6, 7, 8});
        CheckEq(w8.substr(0, 34), "@00FA000000000010282006E0000080001", "FINS batch D006E x8 count=000008");
        Check(w8.size() == 66, "FINS batch x8 frame length = 66", "len=" + std::to_string(w8.size()));
        const std::string w4 = omron::BuildFinsWriteFrame(0, 0x002D, {1, 2, 3, 4});
        CheckEq(w4.substr(20, 10), "002D000004", "FINS batch D002D count field = 000004");
    }

    // ---- FINS response parsing: 227-char frame carrying 50 words
    {
        std::string body = "@00FA000000000010000000";   // 22 char header after '@'
        for (unsigned int i = 0; i < 50; ++i) body += omron::FormatWord(i + 1);
        const std::string rx = body + omron::ComputeFcs(body) + "*\r";
        Check(rx.size() == 227, "FINS response length = 227", "len=" + std::to_string(rx.size()));
        std::vector<unsigned int> words;
        std::string code, msg;
        const bool ok = omron::ParseFinsResponse(rx, words, code, msg);
        Check(ok, "FINS response parses", msg);
        Check(words.size() == 50, "FINS response word count = 50", "n=" + std::to_string(words.size()));
        Check(words.size() == 50 && words[0] == 1 && words[49] == 50, "FINS response first/last word");
        CheckEq(code, "0000", "FINS end code 0000 = normal");

        std::string bad = rx;
        bad[bad.size() - 4] = 'X';
        words.clear();
        Check(!omron::ParseFinsResponse(bad, words, code, msg), "FINS bad FCS rejected", msg);
    }


    // ---- Modbus RTU CRC (standard reference frame)
    {
        std::string pdu;
        pdu.push_back(0x01);
        pdu.push_back(0x03);
        pdu.push_back(0x00);
        pdu.push_back(0x00);
        pdu.push_back(0x00);
        pdu.push_back(0x01);
        const unsigned int crc = modbus::Crc16(pdu);
        Check(crc == 0x0A84, "CRC16(01 03 00 00 00 01) = 0x0A84", "got=0x" + std::to_string(crc));
    }

    // ---- JSON round trip + ASCII-safe escaping for the ANSI interop boundary
    {
        const std::string in = "{\"cmd\":\"act\",\"act\":\"OUT1_ON\",\"value\":\"0001\"}";
        jsonx::Value v;
        std::string err;
        Check(jsonx::parse(in, v, &err), "parse inbound action JSON", err);
        CheckEq(v.get("cmd").asString(), "act", "cmd parsed");
        CheckEq(v.get("act").asString(), "OUT1_ON", "act name parsed");
        CheckEq(v.get("value").asString(), "0001", "value parsed as string");

        jsonx::Value out = jsonx::Value::MakeObject();
        out.set("text", std::string("温度 25.6C"));
        const std::string dumped = out.dump(false, true);
        Check(dumped.find("\\u6e29") != std::string::npos, "non-ASCII escaped for ANSI interop", dumped);
        Check(dumped.find_first_of("\x80\x81") == std::string::npos, "dumped payload is pure ASCII");

        jsonx::Value back;
        Check(jsonx::parse(dumped, back, nullptr), "re-parse escaped JSON");
        CheckEq(back.get("text").asString(), "温度 25.6C", "unicode escape round trip");
    }

    // ---- Named action table: the ONLY place that knows D addresses
    {
        business::ActionMap am;   // defaults = original UI behaviour
        const business::ActionSpec* out1 = am.Find("OUT1_ON");
        Check(out1 != nullptr, "action OUT1_ON exists");
        Check(out1 && out1->reg == "0014", "OUT1_ON -> D0014");
        Check(out1 && out1->value == 0x0001, "OUT1_ON value = 0001");
        Check(am.Find("out1_off") != nullptr, "action lookup is case-insensitive");
        const business::ActionSpec* stop = am.Find("STOP_TEST");
        Check(stop && stop->reg == "001F" && stop->value == 0x0001, "STOP_TEST -> D001F = 0001 (home)");
        const business::ActionSpec* tend = am.Find("TEST_END");
        Check(tend && tend->reg == "001E" && tend->value == 0x0001, "TEST_END -> D001E = 0001");
        const business::ActionSpec* pos = am.Find("SEND_POSITION");
        Check(pos && pos->kind == business::ActionKind::Batch && pos->count == 8, "SEND_POSITION is an 8-word batch");
        CheckEq(am.PositionStart(), "006E", "default position start = 006E");
        Check(am.Find("MODE_TEMP_CAL") && am.Find("MODE_TEMP_CAL")->reg == "0096", "MODE_TEMP_CAL -> D0096");
        Check(am.Find("NOT_AN_ACTION") == nullptr, "unknown action rejected");

        // A named action and the legacy literal must produce the identical frame.
        const std::string byName = device::FuelDevice::PreviewFrame(
            0, omron::AddrEncoding::Hex, 0x14, {static_cast<unsigned int>(out1 ? out1->value : 0)});
        CheckEq(byName.substr(0, 34), "@00FA00000000001028200140000010001",
                "OUT1_ON frame == legacy D_Channel 0014 / D_Data 0001 (FINS/FA)");

        // Config override wins over the built-in table (no rebuild needed).
        jsonx::Value cfg = jsonx::Value::MakeObject();
        cfg.set("position_start", "0020");
        jsonx::Value map = jsonx::Value::MakeObject();
        jsonx::Value runFan = jsonx::Value::MakeObject();
        runFan.set("register", "0020");
        runFan.set("value", "0002");
        map.set("RUN_FAN", runFan);
        cfg.set("map", map);
        am.Override(cfg);
        const business::ActionSpec* fan = am.Find("RUN_FAN");
        Check(fan && fan->reg == "0020" && fan->value == 2, "config can add an action (RUN_FAN -> D0020 = 0002)");
        CheckEq(am.Find("SEND_POSITION")->reg, "0020", "position_start override moves the batch address");

        const std::string catalog = am.Catalog().dump(false, true);
        Check(catalog.find("OUT1_ON") != std::string::npos, "catalog lists action names");
        Check(catalog.find("0020") != std::string::npos, "catalog lists registers");
    }

    // ---- 自动时序已删除（2026-12-01）：这里改为断言"动作表里不再有自动流程入口"，
    //      免得以后有人把 SEQ_START 又加回来，界面上出现一个能自动点火的按钮。
    {
        business::ActionMap am;
        am.LoadDefaults();
        const std::string catalog = am.Catalog().dump(false, true);
        Check(catalog.find("SEQ_START") == std::string::npos, "no SEQ_START: auto sequence has been removed");
        Check(catalog.find("SEQ_ABORT") == std::string::npos, "no SEQ_ABORT: auto sequence has been removed");
        Check(catalog.find("START_TEST") != std::string::npos, "START_TEST still exists (arms session only)");
    }

    // ---- 回读到位灯（旧程序字符位判据）+ 快照键。这里只是"显示用的只读值"，
    //      断言它是只读的：DetectData 里没有任何写入口，界面拿它只能变颜色。
    {
        Check(!LimitDigitIsOne(0x0000, 3), "DM0024=0000 -> 温度未到位");
        // 0010 / 0100 / 1000 分别让左数第 3 / 2 / 1 位成为 "1"（与 Mid(text,3,1) 等一致）
        Check(LimitDigitIsOne(0x0010, 3), "DM0024=0010 -> 温度到位（左数第3位=1）");
        Check(LimitDigitIsOne(0x0100, 2), "DM0024=0100 -> 热流到位（左数第2位=1）");
        Check(LimitDigitIsOne(0x1000, 1), "DM0024=1000 -> 样品到位（左数第1位=1）");
        Check(!LimitDigitIsOne(0x0010, 1), "位不对应时不算到位");
        Check(!LimitDigitIsOne(0x0007, 1) && !LimitDigitIsOne(0x0007, 2) && !LimitDigitIsOne(0x0007, 3),
              "DM0024=0007（模拟端默认）三个灯都不亮");

        DetectData d;
        d.statusLimitRaw = 0x0010;
        d.ackTemp = LimitDigitIsOne(d.statusLimitRaw, 3);
        const std::string j = d.ToJson();
        Check(j.find("\"status_limit_raw\"") != std::string::npos, "snapshot carries status_limit_raw");
        Check(j.find("\"ack_temp\":true") != std::string::npos, "snapshot carries ack_temp");
        Check(j.find("\"ack_heat\"") != std::string::npos, "snapshot carries ack_heat");
        Check(j.find("\"ack_sample\"") != std::string::npos, "snapshot carries ack_sample");
    }

    // ---- Two-point channel scaling (the only honest way to map an unknown ADAM range)
    {
        auto scale = [](double raw, double rl, double el, double rh, double eh) {
            const double span = rh - rl;
            return el + (raw - rl) / span * (eh - el);
        };
        const double v0 = scale(6554.0, 6554.0, 0.0, 32767.0, 10.0);
        const double v1 = scale(32767.0, 6554.0, 0.0, 32767.0, 10.0);
        const double vm = scale((6554.0 + 32767.0) / 2.0, 6554.0, 0.0, 32767.0, 10.0);
        Check(std::fabs(v0 - 0.0) < 1e-9, "scale 4mA -> 0");
        Check(std::fabs(v1 - 10.0) < 1e-9, "scale 20mA -> 10");
        Check(std::fabs(vm - 5.0) < 0.01, "scale mid -> 5");
    }

    // ---- UTF-8 paths: this project lives under "D:\\...\\燃油检测\\...", and the
    //      MSVC narrow CRT cannot open a path with non-ASCII characters.
    {
        const std::string p = "路径检查_probe.txt";
        bool wrote = false;
        if (FILE* fp = util::FopenUtf8(p, "wb")) {
            std::fputs("ok", fp);
            std::fclose(fp);
            wrote = true;
        }
        Check(wrote, "FopenUtf8 writes a file with a non-ASCII name", p);
        std::string content;
        if (FILE* fp = util::FopenUtf8(p, "rb")) {
            char buf[16];
            size_t n = std::fread(buf, 1, sizeof(buf) - 1, fp);
            buf[n] = '\0';
            content = buf;
            std::fclose(fp);
        }
        CheckEq(content, "ok", "FopenUtf8 reads the same non-ASCII file back");
        Check(util::RemoveUtf8(p), "RemoveUtf8 deletes it");
    }

    // ---- 2026-12-06: 5 条流程写死在代码里，auto_flows.json 只许覆盖固定等待时间。
    {
        const std::string path = "auto_flow_hex_selftest_" +
            std::to_string(GetCurrentProcessId()) + ".json";
        const auto writeFixture = [&path](const std::string& text) {
            FILE* fp = util::FopenUtf8(path, "wb");
            if (!fp) return false;
            const bool ok = std::fwrite(text.data(), 1, text.size(), fp) == text.size();
            std::fclose(fp);
            return ok;
        };
        // 文件不在也必须有 5 条内置流程（自动化不依赖配置文件）。
        autoflow::FlowCatalog noFile;
        std::string noFileErr;
        const bool noFileOk = autoflow::LoadCatalog(path, noFile, noFileErr);
        Check(noFileOk && noFile.flows.size() == 5 &&
              autoflow::FindFlow(noFile, "MAIN") != nullptr,
              "builtin flows exist even without auto_flows.json", noFileErr);

        // 只覆盖等待：MAIN 第 2 步（预热 300 s）改成 1234，结构/动作/启用状态全不动。
        const std::string valid =
            "{\"enabled\":false,\"flows\":[{\"id\":\"MAIN\",\"title\":\"hacked\",\"enabled\":false,"
            "\"steps\":[{\"waitMs\":9},{\"waitMs\":1234},{\"act\":\"HACKED\"}]}]}";
        autoflow::FlowCatalog catalog;
        std::string err;
        const bool wrote = writeFixture(valid);
        const bool loaded = wrote && autoflow::LoadCatalog(path, catalog, err);
        const auto* flow = loaded ? autoflow::FindFlow(catalog, "MAIN") : nullptr;
        Check(loaded && flow && flow->steps.size() == 18,
              "flow structure stays builtin (18 steps) whatever the file says", err);
        Check(loaded && flow && flow->steps[1].waitMs == 1234,
              "waitMs override applies to the fixed-wait step");
        Check(loaded && flow && flow->steps[0].waitMs == 0 && flow->steps[0].act == "START_TEST",
              "action steps ignore waitMs override");
        Check(loaded && flow && flow->steps[2].act == "MODE_TEMP_CAL" && flow->enabled,
              "action names and enabled flag cannot be changed by the file");

        // 取 ini 的等待不许被文件覆盖。
        const std::string iniFixture =
            "{\"flows\":[{\"id\":\"SAMPLE_TEST\",\"steps\":[{},{\"waitMs\":1}]}]}";
        autoflow::FlowCatalog iniCatalog;
        std::string iniErr;
        const bool iniWrote = writeFixture(iniFixture);
        const bool iniLoaded = iniWrote && autoflow::LoadCatalog(path, iniCatalog, iniErr);
        const auto* sample = iniLoaded ? autoflow::FindFlow(iniCatalog, "SAMPLE_TEST") : nullptr;
        Check(iniLoaded && sample && sample->steps[1].waitIni == "CANSHUA14" &&
              sample->steps[1].waitMs == 0,
              "ini-driven wait is not overridable from the file");

        // 坏 JSON 只当没有覆盖，内置流程照跑。
        const bool badWrote = writeFixture("{not json");
        autoflow::FlowCatalog badCatalog;
        std::string badErr;
        const bool badLoaded = badWrote && autoflow::LoadCatalog(path, badCatalog, badErr);
        Check(badLoaded && badCatalog.flows.size() == 5,
              "bad json falls back to builtin flows", badErr);

        Check(!util::FileExistsUtf8(path) || util::RemoveUtf8(path),
              "automation flow self-test fixture removed");
    }

    // ---- Config file loads (if present)
    if (!configPath.empty()) {
        jsonx::Value cfg;
        std::string err;
        if (config::LoadBundle(configPath, cfg, err)) {
            Check(true, "core.json + serial.json + modbus.json merge", "");
            device::FuelDevice dev;
            std::string e;
            Check(dev.LoadConfig(cfg, e), "FuelDevice.LoadConfig ok", e);
            std::cout << "       simulate=" << (dev.Simulate() ? "true" : "false")
                      << " write_enabled=" << (dev.WriteEnabled() ? "true" : "false")
                      << " addr=" << dev.PlcAddressEncoding() << "\n";
        } else {
            Check(false, "config bundle loads", err);
        }
    }

    // ---- Modbus TCP: loopback slave, MBAP framing, raw->engineering scaling
    {
        mbnet::LoopbackSlave srv;
        std::string se;
        const bool started = srv.Start(0, &se);
        Check(started, "loopback slave starts on 127.0.0.1 (ephemeral port)", se);
        if (started) {
            std::vector<unsigned int> pt(8);
            for (int i = 0; i < 8; ++i) pt[i] = 2500u + static_cast<unsigned int>(i) * 10u;  // 25.00, 25.10 ...
            srv.SetUnitWords(1, pt);
            std::vector<unsigned int> an(16, 0);
            an[0] = 8000;   // pressure: 8000/20000*250  = 100.00 bar
            an[8] = 8000;   // flow    : 8000/20000*9000 = 3600 L/min
            srv.SetUnitWords(2, an);

            const std::string port = std::to_string(srv.Port());
            const std::string cfgText =
                "{\"enabled\":true,\"poll_ms\":200,\"devices\":["
                "{\"key\":\"pt100\",\"ip\":\"127.0.0.1\",\"port\":" + port +
                ",\"unit\":1,\"function\":4,\"start\":0,\"count\":8,\"channels\":["
                "{\"name\":\"pt1\",\"index\":0,\"signed\":true,\"divide\":100,\"unit\":\"C\"},"
                "{\"name\":\"pt2\",\"index\":1,\"signed\":true,\"divide\":100,\"unit\":\"C\"}]},"
                "{\"key\":\"analog\",\"ip\":\"127.0.0.1\",\"port\":" + port +
                ",\"unit\":2,\"function\":4,\"start\":0,\"count\":16,\"channels\":["
                "{\"name\":\"pressure\",\"index\":0,\"signed\":false,\"raw_low\":0,\"raw_high\":20000,"
                "\"eng_low\":0,\"eng_high\":250,\"unit\":\"bar\"},"
                "{\"name\":\"flow\",\"index\":8,\"signed\":false,\"raw_low\":0,\"raw_high\":20000,"
                "\"eng_low\":0,\"eng_high\":9000,\"unit\":\"L/min\"}]},"
                "{\"key\":\"unknown\",\"ip\":\"127.0.0.1\",\"port\":" + port +
                ",\"unit\":9,\"function\":4,\"start\":0,\"count\":1,\"channels\":["
                "{\"name\":\"ghost\",\"index\":0}]}]}";

            jsonx::Value mbv;
            std::string perr;
            Check(jsonx::parse(cfgText, mbv, &perr), "modbus_tcp test config parses", perr);

            device::ModbusHub hub;
            std::string e;
            Check(hub.Init(mbv, e), "ModbusHub.Init accepts the modbus.json modbus_tcp shape", e);
            hub.PollOnce();

            auto closeEnough = [](double a, double b) { return std::fabs(a - b) < 0.011; };
            double v = 0.0;
            Check(hub.Get("pt1", v) && closeEnough(v, 25.0), "PT100 raw 2500 -> 25.00 C",
                  "v=" + std::to_string(v));
            Check(hub.Get("pt2", v) && closeEnough(v, 25.1), "PT100 raw 2510 -> 25.10 C",
                  "v=" + std::to_string(v));
            Check(hub.Get("pressure", v) && closeEnough(v, 100.0), "analog raw 8000 -> 100.00 bar (0..20000 -> 0..250)",
                  "v=" + std::to_string(v));
            Check(hub.Get("flow", v) && closeEnough(v, 3600.0), "analog raw 8000 -> 3600 L/min (0..20000 -> 0..9000)",
                  "v=" + std::to_string(v));
            Check(hub.AnyOnline(), "hub reports at least one online module");
            Check(srv.Requests() >= 2, "loopback slave served both read requests",
                  "requests=" + std::to_string(srv.Requests()));
            Check(hub.Json().find("exception 0x") != std::string::npos,
                  "unknown unit gets a Modbus exception record, socket stays alive", hub.Json());
            Check(hub.Get("ghost", v) == false, "exception channel publishes no value");

            pt[1] = 0x8000u;
            srv.SetUnitWords(1, pt);
            hub.PollOnce();
            // 2026-12-05：开路哨兵不再判有效性，按原值发布（现场要求"读到什么显示什么"）。
            Check(!hub.IsInvalid("pt2"), "PT100 open-circuit sentinel is published without an invalid flag");
            Check(hub.Get("pt2", v) && closeEnough(v, -327.68),
                  "PT100 sentinel engineering value published as-is",
                  "v=" + std::to_string(v));

            // Signed decode: -1234 -> -12.34 C
            std::vector<unsigned int> neg(8, 0);
            neg[0] = static_cast<unsigned int>(static_cast<unsigned short>(-1234));
            srv.SetUnitWords(1, neg);
            hub.PollOnce();
            Check(hub.Get("pt1", v) && closeEnough(v, -12.34), "raw 0xFB2E decodes as -12.34 C",
                  "v=" + std::to_string(v));
        }
        srv.Stop();
    }

    std::cout << "\n=== " << (g_total - g_fail) << "/" << g_total << " checks passed";
    if (g_fail) std::cout << ", " << g_fail << " FAILED";
    std::cout << " ===\n";
    return g_fail;
}

void PrintFrameCookbook(const std::string& configPath) {
    device::FuelDevice dev;
    jsonx::Value cfg;
    // 三份配置合成后才有 plc / actions（Engine + Serial + Modbus）。
    std::string e, cfgErr;
    if (!config::LoadBundle(configPath, cfg, cfgErr)) {
        std::cerr << cfgErr << "\n";
        return;
    }
    dev.LoadConfig(cfg, e);

    business::ActionMap am;
    am.Override(cfg.get("actions"));

    const bool hexMode = dev.PlcAddressEncoding() != "bcd";
    const omron::AddrEncoding enc = hexMode ? omron::AddrEncoding::Hex : omron::AddrEncoding::Bcd;

    std::cout << "Address encoding in use: " << dev.PlcAddressEncoding() << "\n";
    std::cout << "WPF calls CommonLib.dll in-process: Core_Action(\"<NAME>\", args) -> CoreEngine -> frame below\n\n";
    std::cout << "action name          kind   register  Host Link frame (ASCII, CR shown as \\r)\n";
    std::cout << "---------------------------------------------------------------------------------\n";
    for (const business::ActionSpec* s : am.All()) {
        if (s->kind == business::ActionKind::Local) {
            std::printf("%-20s %-6s %-9s %s\n", s->name.c_str(), "local", "-",
                        "no PLC write (service-side business)");
            continue;
        }
        std::vector<unsigned int> words;
        if (s->kind == business::ActionKind::Batch) {
            for (unsigned int i = 0; i < s->count; ++i) words.push_back(0x0100u * (i + 1));
        } else {
            words.push_back(s->value);
        }
        const bool haveReg = !s->reg.empty();
        const unsigned int addr = haveReg ? static_cast<unsigned int>(
            std::strtoul(s->reg.c_str(), nullptr, hexMode ? 16 : 10)) : 0u;
        const std::string frame = haveReg
            ? device::FuelDevice::PreviewFrame(0, enc, addr, words)
            : std::string();
        std::printf("%-20s %-6s %-9s %s\n", s->name.c_str(),
                    business::ActionKindName(s->kind), s->reg.c_str(),
                    haveReg ? frame.substr(0, frame.size() - 1).c_str() : "(register not configured)");
    }

    std::cout << "\n自动时序：已删除（任何到点自动下发帧的机制都不存在）\n";
    if (!cfg.get("sequence").isArray()) {
        std::cout << "config 里也没有 sequence 表\n";
    } else {
        std::cout << "⚠ config 里仍残留 sequence 表，但代码已不读取它（不会执行）\n";
    }
}



