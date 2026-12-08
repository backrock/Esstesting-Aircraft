#include "json_min.h"
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <sstream>

namespace jsonx {

static const Value kNull;

Value Value::MakeArray() { Value v; v.type_ = Type::Array; return v; }
Value Value::MakeObject() { Value v; v.type_ = Type::Object; return v; }

double Value::asDouble(double def) const {
    if (type_ == Type::Number) return num_;
    if (type_ == Type::Bool) return bool_ ? 1.0 : 0.0;
    if (type_ == Type::String) {
        if (str_.empty()) return def;
        char* end = nullptr;
        const double d = std::strtod(str_.c_str(), &end);
        if (end && *end == '\0') return d;
        return def;
    }
    return def;
}

int64_t Value::asInt(int64_t def) const {
    if (type_ == Type::Number) return static_cast<int64_t>(num_);
    if (type_ == Type::Bool) return bool_ ? 1 : 0;
    if (type_ == Type::String) {
        if (str_.empty()) return def;
        char* end = nullptr;
        // JSON numeric strings are decimal by default: "0024" means 24, not octal 20.
        // Only an explicit 0x/0X prefix is hexadecimal.
        const char* s = str_.c_str();
        const int base = (s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) ? 16 : 10;
        const long long v = std::strtoll(s, &end, base); // accepts 0x prefix
        if (end && *end == '\0') return static_cast<int64_t>(v);
        return def;
    }
    return def;
}

bool Value::asBool(bool def) const {
    if (type_ == Type::Bool) return bool_;
    if (type_ == Type::Number) return num_ != 0.0;
    if (type_ == Type::String) {
        if (str_ == "true" || str_ == "1") return true;
        if (str_ == "false" || str_ == "0") return false;
        return def;
    }
    return def;
}

std::string Value::asString(const std::string& def) const {
    if (type_ == Type::String) return str_;
    if (type_ == Type::Number) {
        char buf[32];
        if (std::fabs(num_ - static_cast<double>(static_cast<long long>(num_))) < 1e-9)
            std::snprintf(buf, sizeof(buf), "%lld", static_cast<long long>(num_));
        else
            std::snprintf(buf, sizeof(buf), "%.6g", num_);
        return std::string(buf);
    }
    if (type_ == Type::Bool) return bool_ ? "true" : "false";
    return def;
}

bool Value::has(const std::string& key) const {
    return type_ == Type::Object && obj_.find(key) != obj_.end();
}

const Value& Value::get(const std::string& key) const {
    if (type_ == Type::Object) {
        auto it = obj_.find(key);
        if (it != obj_.end()) return it->second;
    }
    return kNull;
}

void Value::set(const std::string& key, const Value& v) {
    if (type_ != Type::Object) { type_ = Type::Object; }
    obj_[key] = v;
}

void Value::push(const Value& v) {
    if (type_ != Type::Array) { type_ = Type::Array; }
    arr_.push_back(v);
}

size_t Value::size() const {
    if (type_ == Type::Array) return arr_.size();
    if (type_ == Type::Object) return obj_.size();
    return 0;
}

const Value& Value::at(size_t i) const {
    if (type_ == Type::Array && i < arr_.size()) return arr_[i];
    return kNull;
}

// ---------------------------------------------------------------- escaping

std::string escapeString(const std::string& s, bool escapeNonAscii) {
    std::string out;
    out.reserve(s.size() + 8);
    size_t i = 0;
    while (i < s.size()) {
        const unsigned char c = static_cast<unsigned char>(s[i]);
        if (c < 0x80) {
            switch (c) {
            case '"':  out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\b': out += "\\b"; break;
            case '\f': out += "\\f"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (c < 0x20) {
                    char buf[8];
                    std::snprintf(buf, sizeof(buf), "\\u%04x", c);
                    out += buf;
                } else {
                    out += static_cast<char>(c);
                }
            }
            ++i;
            continue;
        }
        if (!escapeNonAscii) {
            out += static_cast<char>(c);
            ++i;
            continue;
        }
        // Multi-byte UTF-8 -> \uXXXX so the payload stays pure ASCII and can cross
        // an ANSI (LPStr) interop boundary without mojibake.
        unsigned int cp = 0;
        size_t len = 0;
        if ((c & 0xE0) == 0xC0) { cp = c & 0x1Fu; len = 2; }
        else if ((c & 0xF0) == 0xE0) { cp = c & 0x0Fu; len = 3; }
        else if ((c & 0xF8) == 0xF0) { cp = c & 0x07u; len = 4; }

        bool valid = (len > 0 && i + len <= s.size());
        for (size_t k = 1; valid && k < len; ++k) {
            const unsigned char cc = static_cast<unsigned char>(s[i + k]);
            if ((cc & 0xC0) != 0x80) { valid = false; break; }
            cp = (cp << 6) | (cc & 0x3Fu);
        }
        if (!valid) {
            char buf[8];
            std::snprintf(buf, sizeof(buf), "\\u%04x", c);
            out += buf;
            ++i;
            continue;
        }
        if (cp <= 0xFFFF) {
            char buf[8];
            std::snprintf(buf, sizeof(buf), "\\u%04x", cp);
            out += buf;
        } else {
            const unsigned int v = cp - 0x10000u;
            char buf[16];
            std::snprintf(buf, sizeof(buf), "\\u%04x\\u%04x",
                          0xD800u + (v >> 10), 0xDC00u + (v & 0x3FFu));
            out += buf;
        }
        i += len;
    }
    return out;
}

// ---------------------------------------------------------------- dumping

static std::string numberToString(double v) {
    if (!std::isfinite(v)) return "0";
    char buf[40];
    const double rounded = std::floor(v);
    if (std::fabs(v - rounded) < 1e-9 && std::fabs(v) < 1e15) {
        std::snprintf(buf, sizeof(buf), "%lld", static_cast<long long>(rounded));
    } else {
        std::snprintf(buf, sizeof(buf), "%.10g", v);
    }
    return std::string(buf);
}

void Value::dumpImpl(std::string& out, bool pretty, bool escapeNonAscii, int indent) const {
    const std::string pad = pretty ? std::string(static_cast<size_t>(indent) * 2, ' ') : std::string();
    const std::string padIn = pretty ? std::string(static_cast<size_t>(indent + 1) * 2, ' ') : std::string();
    switch (type_) {
    case Type::Null: out += "null"; break;
    case Type::Bool: out += bool_ ? "true" : "false"; break;
    case Type::Number: out += numberToString(num_); break;
    case Type::String:
        out += '"';
        out += escapeString(str_, escapeNonAscii);
        out += '"';
        break;
    case Type::Array: {
        if (arr_.empty()) { out += "[]"; break; }
        out += '[';
        for (size_t i = 0; i < arr_.size(); ++i) {
            if (i) out += ',';
            if (pretty) out += '\n' + padIn;
            arr_[i].dumpImpl(out, pretty, escapeNonAscii, indent + 1);
        }
        if (pretty) out += '\n' + pad;
        out += ']';
        break;
    }
    case Type::Object: {
        if (obj_.empty()) { out += "{}"; break; }
        out += '{';
        bool first = true;
        for (const auto& kv : obj_) {
            if (!first) out += ',';
            first = false;
            if (pretty) out += '\n' + padIn;
            out += '"';
            out += escapeString(kv.first, escapeNonAscii);
            out += "\":";
            if (pretty) out += ' ';
            kv.second.dumpImpl(out, pretty, escapeNonAscii, indent + 1);
        }
        if (pretty) out += '\n' + pad;
        out += '}';
        break;
    }
    }
}

std::string Value::dump(bool pretty, bool escapeNonAscii) const {
    std::string out;
    out.reserve(256);
    dumpImpl(out, pretty, escapeNonAscii, 0);
    return out;
}

// ---------------------------------------------------------------- parsing

namespace {

class Parser {
public:
    Parser(const std::string& s) : s_(s) {}

    bool parseValue(Value& out) {
        skipWs();
        if (pos_ >= s_.size()) return fail("unexpected end of input");
        const char c = s_[pos_];
        switch (c) {
        case '{': return parseObject(out);
        case '[': return parseArray(out);
        case '"': return parseString(out);
        case 't': return parseLiteral("true", Value(true), out);
        case 'f': return parseLiteral("false", Value(false), out);
        case 'n': return parseLiteral("null", Value(), out);
        default: return parseNumber(out);
        }
    }

    const std::string& error() const { return error_; }

private:
    void skipWs() {
        while (pos_ < s_.size()) {
            const char c = s_[pos_];
            if (c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\0') ++pos_;
            else break;
        }
    }

    bool fail(const std::string& msg) {
        if (error_.empty()) {
            std::ostringstream os;
            os << msg << " at offset " << pos_;
            error_ = os.str();
        }
        return false;
    }

    bool parseLiteral(const char* lit, const Value& v, Value& out) {
        const size_t n = std::strlen(lit);
        if (s_.compare(pos_, n, lit) != 0) return fail("bad literal");
        pos_ += n;
        out = v;
        return true;
    }

    bool parseNumber(Value& out) {
        const size_t start = pos_;
        if (pos_ < s_.size() && (s_[pos_] == '-' || s_[pos_] == '+')) ++pos_;
        while (pos_ < s_.size()) {
            const char c = s_[pos_];
            if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') ++pos_;
            else break;
        }
        if (pos_ == start) return fail("bad number");
        const std::string tok = s_.substr(start, pos_ - start);
        char* end = nullptr;
        const double d = std::strtod(tok.c_str(), &end);
        if (!end || *end != '\0') return fail("bad number");
        out = Value(d);
        return true;
    }

    bool parseString(Value& out) {
        if (s_[pos_] != '"') return fail("expected string");
        ++pos_;
        std::string buf;
        while (pos_ < s_.size()) {
            const char c = s_[pos_++];
            if (c == '"') { out = Value(buf); return true; }
            if (c != '\\') { buf += c; continue; }
            if (pos_ >= s_.size()) return fail("bad escape");
            const char e = s_[pos_++];
            switch (e) {
            case '"': buf += '"'; break;
            case '\\': buf += '\\'; break;
            case '/': buf += '/'; break;
            case 'b': buf += '\b'; break;
            case 'f': buf += '\f'; break;
            case 'n': buf += '\n'; break;
            case 'r': buf += '\r'; break;
            case 't': buf += '\t'; break;
            case 'u': {
                if (pos_ + 4 > s_.size()) return fail("bad \\u escape");
                unsigned int cp = 0;
                for (int i = 0; i < 4; ++i) {
                    const char h = s_[pos_ + i];
                    cp <<= 4;
                    if (h >= '0' && h <= '9') cp |= static_cast<unsigned int>(h - '0');
                    else if (h >= 'a' && h <= 'f') cp |= static_cast<unsigned int>(h - 'a' + 10);
                    else if (h >= 'A' && h <= 'F') cp |= static_cast<unsigned int>(h - 'A' + 10);
                    else return fail("bad \\u digit");
                }
                pos_ += 4;
                // Surrogate pair.
                if (cp >= 0xD800 && cp <= 0xDBFF && pos_ + 6 <= s_.size() &&
                    s_[pos_] == '\\' && s_[pos_ + 1] == 'u') {
                    unsigned int lo = 0;
                    bool ok = true;
                    for (int i = 0; i < 4; ++i) {
                        const char h = s_[pos_ + 2 + i];
                        lo <<= 4;
                        if (h >= '0' && h <= '9') lo |= static_cast<unsigned int>(h - '0');
                        else if (h >= 'a' && h <= 'f') lo |= static_cast<unsigned int>(h - 'a' + 10);
                        else if (h >= 'A' && h <= 'F') lo |= static_cast<unsigned int>(h - 'A' + 10);
                        else { ok = false; break; }
                    }
                    if (ok && lo >= 0xDC00 && lo <= 0xDFFF) {
                        cp = 0x10000 + ((cp - 0xD800) << 10) + (lo - 0xDC00);
                        pos_ += 6;
                    }
                }
                appendUtf8(buf, cp);
                break;
            }
            default: return fail("bad escape char");
            }
        }
        return fail("unterminated string");
    }

    static void appendUtf8(std::string& buf, unsigned int cp) {
        if (cp < 0x80) {
            buf += static_cast<char>(cp);
        } else if (cp < 0x800) {
            buf += static_cast<char>(0xC0 | (cp >> 6));
            buf += static_cast<char>(0x80 | (cp & 0x3F));
        } else if (cp < 0x10000) {
            buf += static_cast<char>(0xE0 | (cp >> 12));
            buf += static_cast<char>(0x80 | ((cp >> 6) & 0x3F));
            buf += static_cast<char>(0x80 | (cp & 0x3F));
        } else {
            buf += static_cast<char>(0xF0 | (cp >> 18));
            buf += static_cast<char>(0x80 | ((cp >> 12) & 0x3F));
            buf += static_cast<char>(0x80 | ((cp >> 6) & 0x3F));
            buf += static_cast<char>(0x80 | (cp & 0x3F));
        }
    }

    bool parseArray(Value& out) {
        ++pos_; // '['
        out = Value::MakeArray();
        skipWs();
        if (pos_ < s_.size() && s_[pos_] == ']') { ++pos_; return true; }
        while (true) {
            Value item;
            if (!parseValue(item)) return false;
            out.push(item);
            skipWs();
            if (pos_ >= s_.size()) return fail("unterminated array");
            if (s_[pos_] == ',') { ++pos_; continue; }
            if (s_[pos_] == ']') { ++pos_; return true; }
            return fail("expected , or ]");
        }
    }

    bool parseObject(Value& out) {
        ++pos_; // '{'
        out = Value::MakeObject();
        skipWs();
        if (pos_ < s_.size() && s_[pos_] == '}') { ++pos_; return true; }
        while (true) {
            skipWs();
            Value key;
            if (!parseString(key)) return false;
            skipWs();
            if (pos_ >= s_.size() || s_[pos_] != ':') return fail("expected :");
            ++pos_;
            Value val;
            if (!parseValue(val)) return false;
            out.set(key.asString(), val);
            skipWs();
            if (pos_ >= s_.size()) return fail("unterminated object");
            if (s_[pos_] == ',') { ++pos_; continue; }
            if (s_[pos_] == '}') { ++pos_; return true; }
            return fail("expected , or }");
        }
    }

    const std::string& s_;
    size_t pos_ = 0;
    std::string error_;
};

} // namespace

bool parse(const std::string& text, Value& out, std::string* error) {
    Parser p(text);
    if (!p.parseValue(out)) {
        if (error) *error = p.error();
        return false;
    }
    if (error) error->clear();
    return true;
}

} // namespace jsonx
