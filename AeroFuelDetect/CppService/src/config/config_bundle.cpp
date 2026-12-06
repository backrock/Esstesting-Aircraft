#include "config/config_bundle.h"

#include "util/fileio.h"
#include "util/paths.h"

namespace config {

std::string DefaultCorePath() {
    return util::JoinPath(util::ModuleDir(), "Engine\\config\\core.json");
}

std::string BundleRootOf(const std::string& corePath) {
    // core.json 位于 <bin>\Engine\config\core.json，因此根目录要上溯三级。
    return util::ParentDirOf(util::ParentDirOf(util::ParentDirOf(corePath)));
}

bool LoadOne(const std::string& path, jsonx::Value& out, std::string& err) {
    bool ok = false;
    const std::string text = util::ReadTextUtf8(path, ok);
    if (!ok || text.empty()) {
        err = "config not found: " + path;
        return false;
    }
    std::string perr;
    if (!jsonx::parse(text, out, &perr) || !out.isObject()) {
        err = "config JSON error: " + path + " (" + perr + ")";
        return false;
    }
    return true;
}

bool LoadBundle(const std::string& corePath, jsonx::Value& out, std::string& err) {
    if (!LoadOne(corePath, out, err)) return false;
    const std::string root = BundleRootOf(corePath);
    const std::string sides[] = {
        util::JoinPath(root, "Serial\\config\\serial.json"),
        util::JoinPath(root, "Modbus\\config\\modbus.json"),
    };
    for (const std::string& p : sides) {
        jsonx::Value side;
        if (!LoadOne(p, side, err)) return false;
        for (const auto& kv : side.members()) out.set(kv.first, kv.second);
    }
    return true;
}

} // namespace config
