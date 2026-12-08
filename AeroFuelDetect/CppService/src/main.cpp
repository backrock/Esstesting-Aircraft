// main.cpp — CppService.exe 的唯一入口，只做三件事：
//   1) 把 wchar 命令行转成 std::string（UTF-8）；
//   2) 把参数整理成 ToolCtx；
//   3) 按模块问“这条命令是不是你的”——各模块的 test main 都在 src/tools/。
// 真正的业务/探针代码不在这个文件里；这里只保留分发和 headless 常驻。
#include "tools/tools.h"

using namespace afd;

int wmain(int argc, wchar_t** argv) {
    SetConsoleOutputCP(CP_UTF8);
    std::vector<std::string> args;
    for (int i = 1; i < argc; ++i) {
        const std::wstring w(argv[i]);
        std::string ascii;
        const int n = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                                          nullptr, 0, nullptr, nullptr);
        ascii.resize(static_cast<size_t>(n > 0 ? n : 0));
        if (n > 0) WideCharToMultiByte(CP_UTF8, 0, w.c_str(), static_cast<int>(w.size()),
                                       &ascii[0], n, nullptr, nullptr);
        args.push_back(ascii);
    }
    // 配置路径写在命令前面也允许：CppService.exe <cfg.json> --snapshot。
    if (args.size() > 1 && args[0].size() > 5 &&
        args[0].compare(args[0].size() - 5, 5, ".json") == 0) {
        const std::string cfgArg = args[0];
        args.erase(args.begin());
        args.push_back(cfgArg);
    }

    // 原始地址/值写入（cmd=write/batch、旧 ALabel10a）默认关闭。
    // 只有显式带 --allow-raw-write 的台架诊断才打开；正常 UI 不传这个参数。
    bool allowRawWrite = false;
    for (auto it = args.begin(); it != args.end();) {
        if (*it == "--allow-raw-write") {
            allowRawWrite = true;
            it = args.erase(it);
        } else {
            ++it;
        }
    }
    CoreEngine::Instance().SetAllowRawWrite(allowRawWrite);
    g_allowRawWrite = allowRawWrite;

    ToolCtx ctx;
    ctx.args = args;
    ctx.arg1 = args.empty() ? std::string() : args[0];
    for (const auto& a : args) {
        if (a.size() > 5 && a.compare(a.size() - 5, 5, ".json") == 0) ctx.cfgPath = a;
    }

    if (ctx.arg1 == "--help" || ctx.arg1 == "-h" || ctx.arg1 == "/?") {
        PrintHelp();
        return 0;
    }

    // 各模块的 test main：认领就返回它的退出码，不认领返回 kNotMine。
    // 顺序无所谓，命令名互不重叠。
    int (*const kTestMains[])(const ToolCtx&) = {
        TestMainEngine, TestMainSerial, TestMainModbus, TestMainDevice, TestMainProbe,
    };
    for (const auto entry : kTestMains) {
        const int rc = entry(ctx);
        if (rc != kNotMine) return rc;
    }

    // 未知的 --xxx 不再静默落进"headless 服务"，否则命令行上看着就是卡住不退出。
    if (!ctx.arg1.empty() && ctx.arg1.rfind("--", 0) == 0) {
        std::cerr << "unknown option: " << ctx.arg1 << "  (run with --help)\n";
        return 2;
    }

    // 无命令（或只给了 cfg）：headless 常驻，Ctrl+C 退出。
    std::string err;
    if (!CoreEngine::Instance().Start(ctx.cfgPath, err)) {
        std::cerr << "core start failed: " << err << "\n";
        return 3;
    }

    g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);
    std::cout << "\nCore running (headless). Press Ctrl+C to stop.\n" << std::flush;

    WaitForSingleObject(g_stopEvent, INFINITE);
    CoreEngine::Instance().Stop();
    util::Logger::Instance().Shutdown();
    CloseHandle(g_stopEvent);
    return 0;
}
