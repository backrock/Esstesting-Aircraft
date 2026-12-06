#pragma once
// IniSetting.ini 的唯一持有者（[Parameter] 的键值常驻内存）。
//
// 2026-12-06：从 CoreEngine 搬出来。规则：
//   - 启动时 Load 一次，之后所有读取走内存，不再读硬盘；
//   - 保存 = 先改内存 → 再写盘；写盘失败把内存回滚并返回错误；
//   - 界面要的"表单口径"（basic / position / test 三段）在这里组装，
//     CoreEngine 只负责套一层 {ok, data}。
#include <map>
#include <string>
#include <utility>
#include <vector>

#include "util/json_min.h"

namespace config {

class IniStore {
public:
    bool Load(const std::string& path, std::string& err);
    bool Loaded() const { return !path_.empty(); }
    const std::string& Path() const { return path_; }

    const std::map<std::string, std::string>& Values() const { return values_; }

    int Int(const std::string& key, int def) const;
    double Double(const std::string& key, double def) const;
    std::string String(const std::string& key, const std::string& def = "") const;

    // 内存先改，再落盘；落盘失败回滚内存。keys 只写给定项，其余保持原样。
    bool Save(const std::vector<std::pair<std::string, std::string>>& kvs, std::string& err);

    // count / values / basic（Form1B）/ position（Form1C）/ test（Form1D）。
    jsonx::Value View() const;

private:
    std::string path_;
    std::map<std::string, std::string> values_;
};

} // namespace config
