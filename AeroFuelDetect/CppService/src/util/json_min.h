#pragma once
// ============================================================================
// 极简 JSON 读写（零依赖，不用第三方库）
// ----------------------------------------------------------------------------
// 范围：只覆盖本工程需要的语法——对象/数组/字符串/数字/布尔/空，
// 够 core.json、serial.json、modbus.json、IPC 快照消息使用。不支持注释、不支持
// 尾逗号、不支持 NaN。
//
// 用法要点：
//   jsonx::Value v = jsonx::Value::MakeObject();
//   v.set("t1", 25.3);            // 写
//   v.get("t1").asDouble(0.0);    // 读，带默认值（键不存在时返回默认值，不抛异常）
//   v.dump(false, true);          // 序列化成字符串（第二个参数 = 输出换行便于阅读）
//
// 因为配置里有中文键值的中转，dump 出来的字符串是 UTF-8（不是 \uXXXX 转义），
// 界面与日志里直接能看到中文。改这里要同步检查 WPF 侧的 JSON 解析。
// ============================================================================
// Minimal dependency-free JSON reader/writer.
// Scope: enough for IPC messages and config files. No external libraries.
#include <string>
#include <vector>
#include <map>
#include <cstdint>

namespace jsonx {

enum class Type { Null, Bool, Number, String, Array, Object };

class Value {
public:
    Value() = default;
    explicit Value(bool v) : type_(Type::Bool), bool_(v) {}
    explicit Value(double v) : type_(Type::Number), num_(v) {}
    explicit Value(int v) : type_(Type::Number), num_(static_cast<double>(v)) {}
    explicit Value(long long v) : type_(Type::Number), num_(static_cast<double>(v)) {}
    explicit Value(const char* v) : type_(Type::String), str_(v ? v : "") {}
    explicit Value(const std::string& v) : type_(Type::String), str_(v) {}

    static Value MakeArray();
    static Value MakeObject();

    Type type() const { return type_; }
    bool isNull() const { return type_ == Type::Null; }
    bool isObject() const { return type_ == Type::Object; }
    bool isArray() const { return type_ == Type::Array; }
    bool isNumber() const { return type_ == Type::Number; }
    bool isString() const { return type_ == Type::String; }
    bool isBool() const { return type_ == Type::Bool; }

    // Lenient numeric conversion (accepts numeric strings such as "0014").
    double asDouble(double def = 0.0) const;
    int64_t asInt(int64_t def = 0) const;
    bool asBool(bool def = false) const;
    std::string asString(const std::string& def = "") const;

    // Object helpers.
    bool has(const std::string& key) const;
    const Value& get(const std::string& key) const;
    void set(const std::string& key, const Value& v);
    void set(const std::string& key, double v) { set(key, Value(v)); }
    void set(const std::string& key, int v) { set(key, Value(static_cast<double>(v))); }
    void set(const std::string& key, long long v) { set(key, Value(static_cast<double>(v))); }
    void set(const std::string& key, const std::string& v) { set(key, Value(v)); }
    void set(const std::string& key, const char* v) { set(key, Value(v)); }
    void set(const std::string& key, bool v) { set(key, Value(v)); }
    const std::map<std::string, Value>& members() const { return obj_; }

    // Array helpers.
    void push(const Value& v);
    size_t size() const;
    const Value& at(size_t i) const;

    // Serialization. escapeNonAscii=true keeps the payload pure ASCII
    // (non-ASCII characters are emitted as \uXXXX), which is required when the
    // text has to cross an ANSI (LPStr) interop boundary.
    std::string dump(bool pretty = false, bool escapeNonAscii = true) const;

private:
    void dumpImpl(std::string& out, bool pretty, bool escapeNonAscii, int indent) const;

    Type type_ = Type::Null;
    bool bool_ = false;
    double num_ = 0.0;
    std::string str_;
    std::vector<Value> arr_;
    std::map<std::string, Value> obj_;
};

// Parses one JSON document. Returns false on syntax error; error text optional.
bool parse(const std::string& text, Value& out, std::string* error = nullptr);

// Escapes a C string into a JSON string literal body (without surrounding quotes).
std::string escapeString(const std::string& s, bool escapeNonAscii);

} // namespace jsonx
