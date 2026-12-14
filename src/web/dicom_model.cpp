// SIAARA DICOM Toolkit - value helpers shared by the DICOM JSON and XML encoders.
#include "web/dicom_model.hpp"

#include "dict/dictionary.hpp"

#include "core/number.hpp"

#include <cmath>
#include <cstdint>
#include <cstring>
#include <iomanip>
#include <ios>
#include <limits>
#include <locale>
#include <memory>
#include <sstream>
#include <type_traits>
#include <string>
#include <string_view>
#include <vector>

namespace siaara::web::detail {

std::string tag_hex(Tag t) {
    static constexpr char kHex[] = "0123456789ABCDEF";
    std::string s(8, '0');
    for (int i = 0; i < 8; ++i) s[static_cast<std::size_t>(7 - i)] = kHex[(t >> (4 * i)) & 15u];
    return s;
}

std::optional<Tag> parse_tag_hex(std::string_view s) noexcept {
    if (s.size() != 8) return std::nullopt;
    Tag t = 0;
    for (char c : s) {
        std::uint32_t d = 0;
        if (c >= '0' && c <= '9') d = static_cast<std::uint32_t>(c - '0');
        else if (c >= 'A' && c <= 'F') d = static_cast<std::uint32_t>(c - 'A' + 10);
        else if (c >= 'a' && c <= 'f') d = static_cast<std::uint32_t>(c - 'a' + 10);
        else return std::nullopt;
        t = (t << 4) | d;
    }
    return t;
}

Bytes to_bytes(std::vector<std::uint8_t>&& v) {
    if (v.empty()) return Bytes();
    auto store = std::make_shared<std::vector<std::uint8_t>>(std::move(v));
    const std::uint8_t* p = store->data();
    const std::size_t n = store->size();
    return Bytes(std::shared_ptr<const void>(store, store.get()), p, n);
}

Bytes to_bytes(std::string&& s) {
    if (s.empty()) return Bytes();
    auto store = std::make_shared<std::string>(std::move(s));
    const auto* p = reinterpret_cast<const std::uint8_t*>(store->data());
    const std::size_t n = store->size();
    return Bytes(std::shared_ptr<const void>(store, store.get()), p, n);
}

bool is_ascii(std::string_view s) noexcept {
    for (char c : s)
        if (static_cast<unsigned char>(c) >= 0x80) return false;
    return true;
}

bool person_name_fits(std::string_view raw, std::size_t max_groups, std::size_t max_components) {
    for (const auto v : split_values(raw, VR::PN)) {
        std::size_t groups = 1, components = 1;
        for (const char c : v) {
            if (c == '=') {
                if (++groups > max_groups) return false;
                components = 1;
            } else if (c == '^' && max_components && ++components > max_components) {
                return false;
            }
        }
    }
    return true;
}

std::string tag_text(Tag tag) {
    static constexpr char hex[] = "0123456789ABCDEF";
    std::string out = "(0000,0000)";
    for (int i = 0; i < 4; ++i) {
        out[static_cast<std::size_t>(4 - i)] = hex[(tag >> (16 + 4 * i)) & 0xFu];
        out[static_cast<std::size_t>(9 - i)] = hex[(tag >> (4 * i)) & 0xFu];
    }
    return out;
}

VR dictionary_vr_for_un(Tag tag, std::span<const std::uint8_t> bytes) noexcept {
    if (tag_is_private(tag)) return VR::UN;
    // R-249: command (0000) and file meta (0002) groups and every group length stay UN.
    const std::uint16_t group = static_cast<std::uint16_t>(tag >> 16);
    if (group == 0x0000 || group == 0x0002 || (tag & 0xFFFFu) == 0) return VR::UN;
    const dict::Entry* d = dict::lookup(tag);
    if (!d || d->vr_alt != VR::None || d->vr_alt2 != VR::None) return VR::UN;
    const VR v = d->vr;
    if (v == VR::None || v == VR::UN || v == VR::SQ || !vr_is_known(v)) return VR::UN;
    if (const std::size_t w = vr_value_size(v); w > 1 && bytes.size() % w) return VR::UN;  // fixed-size values only
    // R-245 / T-1 (Arun, 13 Dec): a text VR only when every byte is printable ASCII (no ESC or
    // other control byte), which reads the same in every character set; otherwise the value
    // stays UN with its bytes, so nothing is ever re-decoded in a character set it wasn't in.
    if (vr_is_string(v))
        for (const std::uint8_t b : bytes)
            if (b < 0x20 || b > 0x7E) return VR::UN;
    return v;
}

Charset charset_of(const Dataset& ds, const Charset& inherited) {
    return Charset{charset::character_set_of(ds, &inherited.set)};
}

bool vr_is_charset_text(VR vr) noexcept {
    return vr == VR::SH || vr == VR::LO || vr == VR::ST || vr == VR::LT || vr == VR::UC || vr == VR::UT ||
           vr == VR::PN;
}

std::vector<std::string_view> split_values(std::string_view raw, VR vr) {
    std::vector<std::string_view> out;
    if (vr == VR::LT || vr == VR::ST || vr == VR::UT || vr == VR::UR) {
        // Single valued; only trailing padding is insignificant (UR: leading too, PS3.5 6.2).
        auto v = trim_value(raw, vr);
        if (vr == VR::UR) while (!v.empty() && v.front() == ' ') v.remove_prefix(1);
        if (!v.empty()) out.push_back(v);
        return out;
    }
    if (trim_value(raw, vr).empty() && raw.find('\\') == std::string_view::npos) return out;
    std::size_t start = 0;
    for (;;) {
        const auto pos = raw.find('\\', start);
        const auto part = raw.substr(start, pos == std::string_view::npos ? std::string_view::npos : pos - start);
        out.push_back(trim_value(part, vr));
        if (pos == std::string_view::npos) break;
        start = pos + 1;
    }
    return out;
}

bool vr_is_text(VR vr) noexcept {
    switch (vr) {
        case VR::AE: case VR::AS: case VR::CS: case VR::DA: case VR::DS: case VR::DT: case VR::IS:
        case VR::LO: case VR::LT: case VR::PN: case VR::SH: case VR::ST: case VR::TM: case VR::UC:
        case VR::UI: case VR::UR: case VR::UT:
            return true;
        default:
            return false;
    }
}

bool text_has_no_exact_form(std::string_view raw, VR vr, const Charset& cs, bool for_xml) {
    std::string d;
    if (!decode_value(raw, vr, cs, true, d)) return true;
    if (!for_xml) return false;
    // R13-1: check the values as the XML writer emits them, after the VR's padding is removed
    // (the trailing NUL of an odd-length UI, trailing spaces of the other VRs), not the raw value.
    for (const std::string_view v : split_values(d, vr)) {
        for (std::size_t i = 0; i < v.size(); ++i) {
            const auto c = static_cast<unsigned char>(v[i]);
            if (c < 0x20 && c != '\t' && c != '\n' && c != '\r') return true;
            if (c == 0xEF && i + 2 < v.size() && static_cast<unsigned char>(v[i + 1]) == 0xBF &&
                (static_cast<unsigned char>(v[i + 2]) == 0xBE || static_cast<unsigned char>(v[i + 2]) == 0xBF))
                return true;
        }
    }
    return false;
}

bool decode_value(std::string_view raw, VR vr, const Charset& cs, bool strict, std::string& out) {
    static const charset::CharacterSet kDefault{};
    const charset::CharacterSet& set = charset::vr_uses_character_set(vr) ? cs.set : kDefault;
    std::size_t replaced = 0;
    out = charset::decode(raw, set, charset::text_kind(vr), &replaced);
    return !(strict && replaced != 0);
}

namespace {

struct Decimal {
    bool neg = false;
    std::string digits;   // significant digits, no leading zeros (empty = zero)
    std::int64_t exp10 = 0;  // value = digits * 10^exp10
};

// Parses a JSON number token into its exact decimal form.
bool decompose(std::string_view s, Decimal& d) {
    if (!json::is_number_token(s)) return false;
    std::size_t i = 0;
    if (s[i] == '-') { d.neg = true; ++i; }
    std::int64_t frac = 0;
    for (; i < s.size() && s[i] >= '0' && s[i] <= '9'; ++i)
        if (!(d.digits.empty() && s[i] == '0')) d.digits.push_back(s[i]);
    if (i < s.size() && s[i] == '.') {
        for (++i; i < s.size() && s[i] >= '0' && s[i] <= '9'; ++i) {
            ++frac;
            if (!(d.digits.empty() && s[i] == '0')) d.digits.push_back(s[i]);
        }
    }
    std::int64_t e = 0;
    if (i < s.size() && (s[i] == 'e' || s[i] == 'E')) {
        ++i;
        bool eneg = false;
        if (s[i] == '+' || s[i] == '-') eneg = s[i++] == '-';
        for (; i < s.size(); ++i)
            if (e < 1'000'000'000) e = e * 10 + (s[i] - '0');
        if (eneg) e = -e;
    }
    // Remove trailing zeros of the significand into the exponent.
    std::int64_t tz = 0;
    while (!d.digits.empty() && d.digits.back() == '0') { d.digits.pop_back(); ++tz; }
    d.exp10 = e - frac + tz;
    return true;
}

}  // namespace

std::optional<std::uint64_t> parse_uint(std::string_view s, std::uint64_t max) {
    Decimal d;
    if (!decompose(s, d)) return std::nullopt;
    if (d.digits.empty()) return 0;
    if (d.neg || d.exp10 < 0) return std::nullopt;
    if (static_cast<std::int64_t>(d.digits.size()) + d.exp10 > 20) return std::nullopt;
    std::uint64_t v = 0;
    for (char c : d.digits)
        if (!checked_mul(v, 10, v) || !checked_add(v, static_cast<std::uint64_t>(c - '0'), v)) return std::nullopt;
    for (std::int64_t k = 0; k < d.exp10; ++k)
        if (!checked_mul(v, 10, v)) return std::nullopt;
    if (v > max) return std::nullopt;
    return v;
}

std::optional<std::int64_t> parse_int(std::string_view s, std::int64_t min, std::int64_t max) {
    Decimal d;
    if (!decompose(s, d)) return std::nullopt;
    if (d.digits.empty()) return 0;
    if (d.exp10 < 0) return std::nullopt;
    if (static_cast<std::int64_t>(d.digits.size()) + d.exp10 > 20) return std::nullopt;
    std::uint64_t mag = 0;
    for (char c : d.digits)
        if (!checked_mul(mag, 10, mag) || !checked_add(mag, static_cast<std::uint64_t>(c - '0'), mag)) return std::nullopt;
    for (std::int64_t k = 0; k < d.exp10; ++k)
        if (!checked_mul(mag, 10, mag)) return std::nullopt;
    std::int64_t v = 0;
    if (d.neg) {
        if (mag > static_cast<std::uint64_t>(INT64_MAX) + 1u) return std::nullopt;
        v = mag == static_cast<std::uint64_t>(INT64_MAX) + 1u ? INT64_MIN : -static_cast<std::int64_t>(mag);
    } else {
        if (mag > static_cast<std::uint64_t>(INT64_MAX)) return std::nullopt;
        v = static_cast<std::int64_t>(mag);
    }
    if (v < min || v > max) return std::nullopt;
    return v;
}

bool number_is_safe(std::string_view v, VR vr) noexcept {
    if (!json::is_number_token(v)) return false;
    // Count significant digits and find the exponent.
    std::size_t sig = 0;
    bool started = false, any_frac_or_exp = false;
    std::size_t pending_zeros = 0;
    std::int64_t e = 0;
    for (std::size_t i = 0; i < v.size(); ++i) {
        const char c = v[i];
        if (c == '.') { any_frac_or_exp = true; continue; }
        if (c == 'e' || c == 'E') {
            any_frac_or_exp = true;
            std::size_t j = i + 1;
            bool neg = false;
            if (j < v.size() && (v[j] == '+' || v[j] == '-')) neg = v[j++] == '-';
            for (; j < v.size(); ++j)
                if (e < 100000) e = e * 10 + (v[j] - '0');
            if (neg) e = -e;
            break;
        }
        if (c < '0' || c > '9') continue;
        if (c == '0') {
            if (started) ++pending_zeros;
            continue;
        }
        started = true;
        sig += pending_zeros + 1;
        pending_zeros = 0;
    }
    if (vr == VR::IS) {
        if (any_frac_or_exp) return false;
        return sig + pending_zeros <= 15;
    }
    return sig <= 15 && e >= -300 && e <= 300;
}

namespace {

template <class F>
std::optional<F> parse_float_t(std::string_view s) {
    if (!json::is_number_token(s)) return std::nullopt;
    // Correctly rounded, locale-independent conversion (istream >> double/float is unreliable on
    // libc++ near the range limits). Floats go through double; every float is exactly a double.
    auto d = parse_decimal_c(s);
    if (!d) return std::nullopt;
    if constexpr (std::is_same_v<F, float>) {
        const auto f = static_cast<float>(*d);
        if (!std::isfinite(f)) return std::nullopt;
        return f;
    } else {
        return *d;
    }
}

template <class F>
std::string format_float_t(F v, int max_precision) {
    if (std::isnan(v)) return "NaN";
    if (std::isinf(v)) return v < 0 ? "-Infinity" : "Infinity";
    std::ostringstream out;
    out.imbue(std::locale::classic());
    for (int p = 1; p <= max_precision; ++p) {
        out.str(std::string());
        out << std::setprecision(p) << v;
        std::optional<F> back;
        if constexpr (std::is_same_v<F, float>) {
            auto d = parse_float_t<double>(out.str());
            if (d) back = static_cast<float>(*d);
        } else {
            back = parse_float_t<F>(out.str());
        }
        if (back && (*back == v) && (std::signbit(*back) == std::signbit(v))) return out.str();
    }
    out.str(std::string());
    out << std::setprecision(max_precision) << v;
    return out.str();
}

}  // namespace

std::optional<double> parse_double(std::string_view s) { return parse_float_t<double>(s); }
// Floats are parsed through double: libc++'s `istream >> float` rejects some valid tokens near the
// float range limits (seen on macOS), and every float value is exactly representable as a double.
std::optional<float> parse_float(std::string_view s) {
    auto d = parse_float_t<double>(s);
    if (!d) return std::nullopt;
    const auto f = static_cast<float>(*d);
    if (!std::isfinite(f)) return std::nullopt;
    return f;
}
std::string format_double(double v) { return format_float_t<double>(v, 17); }
std::string format_float(float v) { return format_float_t<float>(v, 9); }

Status encapsulated_stream(const Element& e, std::vector<std::uint8_t>& out) {
    out.clear();
    std::uint64_t total = 8;
    for (const auto& f : e.fragments) {
        std::uint64_t t = 0;
        if (!checked_add(total, 9, t) || !checked_add(t, f.size(), total))
            return Status(Errc::LimitExceeded, "encapsulated data too large", 0, e.tag);
    }
    if (total > SIZE_MAX / 2) return Status(Errc::LimitExceeded, "encapsulated data too large", 0, e.tag);
    out.reserve(static_cast<std::size_t>(total));
    auto put32 = [&](std::uint32_t v) {
        std::uint8_t b[4];
        store_le32(b, v);
        out.insert(out.end(), b, b + 4);
    };
    auto put_tag = [&](Tag t) {
        std::uint8_t b[4];
        store_le16(b, tag_group(t));
        store_le16(b + 2, tag_element(t));
        out.insert(out.end(), b, b + 4);
    };
    for (const auto& f : e.fragments) {
        const std::uint64_t len = static_cast<std::uint64_t>(f.size()) + (f.size() & 1u);
        if (len >= kUndefinedLength) return Status(Errc::LimitExceeded, "fragment too large", 0, e.tag);
        put_tag(tags::Item);
        put32(static_cast<std::uint32_t>(len));
        out.insert(out.end(), f.data(), f.data() + f.size());
        if (f.size() & 1u) out.push_back(0);
    }
    // The Sequence Delimitation Item ends the encoding but is not written: the value is the
    // item stream (the form other implementations exchange); the parser accepts both.
    return Status::ok();
}

bool parse_encapsulated_stream(const std::vector<std::uint8_t>& data, std::vector<Bytes>& fragments) {
    fragments.clear();
    const std::size_t n = data.size();
    if (n < 8) return false;
    auto shared = std::make_shared<std::vector<std::uint8_t>>(data);
    std::shared_ptr<const void> owner(shared, shared.get());
    const std::uint8_t* p = shared->data();
    std::size_t pos = 0;
    while (n - pos >= 8) {
        const Tag t = (static_cast<Tag>(load_le16(p + pos)) << 16) | load_le16(p + pos + 2);
        const std::uint32_t len = load_le32(p + pos + 4);
        pos += 8;
        if (t == tags::SequenceDelimitationItem) return len == 0 && pos == n && !fragments.empty();
        if (t != tags::Item || len == kUndefinedLength || len > n - pos) return false;
        fragments.emplace_back(owner, p + pos, len);
        pos += len;
    }
    // Item stream without the delimiter: must end exactly at the last item.
    return pos == n && fragments.size() >= 1;
}

namespace {
// True when a text element that uses the character set holds a byte >= 0x80, or an ESC (0x1B, R-268:
// all-ASCII ISO 2022 escapes would otherwise be reinterpreted under a kept ISO 2022 term), in `ds`
// itself or in an item below it that has no (0008,0005) of its own (an item with its own is a scope
// of its own).
bool scope_has_non_ascii(const Dataset& ds) {
    std::vector<const Dataset*> todo{&ds};
    while (!todo.empty()) {
        const Dataset* d = todo.back();
        todo.pop_back();
        for (const Element& e : d->elements()) {
            if (e.vr == VR::SQ) {
                for (const Dataset& item : e.items)
                    if (!item.contains(tags::SpecificCharacterSet)) todo.push_back(&item);
                continue;
            }
            if (!charset::vr_uses_character_set(e.vr)) continue;
            for (std::uint8_t b : e.value.span())
                if (b >= 0x80 || b == 0x1B) return true;
        }
    }
    return false;
}
}  // namespace

void apply_utf8_charset(Dataset& ds, bool any_non_ascii) {
    (void)any_non_ascii;  // decided from the data itself below (R-268: ESC counts too)
    bool changed = false;
    // R-269: the top level follows the same scope rule as items: ISO_IR 192 only when its own text
    // (or that of items inheriting from it) came in non-ASCII.
    if (scope_has_non_ascii(ds)) {
        const auto raw = ds.get_raw_string(tags::SpecificCharacterSet);
        if (!raw || trim_value(*raw, VR::CS) != "ISO_IR 192") {
            (void)ds.set_string(tags::SpecificCharacterSet, VR::CS, "ISO_IR 192");
            changed = true;
        }
    }
    // T-4 (14 Dec 2026): the readers hand every text value over as UTF-8, also inside a sequence
    // item that carries its own (0008,0005). Such an item whose text (its own, or that of items
    // inheriting from it) holds non-ASCII bytes gets ISO_IR 192 too, so the term describes the
    // bytes; an item whose text is all ASCII keeps its term. The text itself is never changed.
    std::vector<Dataset*> todo{&ds};
    while (!todo.empty()) {
        Dataset* d = todo.back();
        todo.pop_back();
        for (Element& e : d->elements()) {
            if (e.vr != VR::SQ) continue;
            for (Dataset& item : e.items) {
                todo.push_back(&item);
                const auto own = item.get_raw_string(tags::SpecificCharacterSet);
                if (!own || trim_value(*own, VR::CS) == "ISO_IR 192" || !scope_has_non_ascii(item)) continue;
                (void)item.set_string(tags::SpecificCharacterSet, VR::CS, "ISO_IR 192");
                changed = true;
            }
        }
    }
    if (changed) propagate_inherited_charset(ds);
}

Status encode_number(VR vr, std::string_view text, bool is_json_string, std::vector<std::uint8_t>& out) {
    // Strings may carry surrounding spaces (e.g. XML text); numbers never do.
    while (!text.empty() && (text.front() == ' ' || text.front() == '\t' || text.front() == '\n' || text.front() == '\r')) text.remove_prefix(1);
    while (!text.empty() && (text.back() == ' ' || text.back() == '\t' || text.back() == '\n' || text.back() == '\r')) text.remove_suffix(1);
    std::uint8_t b[8];
    auto bad = [&]() { return Status(Errc::Malformed, std::string("invalid ") + std::string(vr_name(vr)) + " value"); };
    switch (vr) {
        case VR::US: { auto v = parse_uint(text, 0xFFFF); if (!v) return bad(); store_le16(b, static_cast<std::uint16_t>(*v)); out.insert(out.end(), b, b + 2); break; }
        case VR::SS: { auto v = parse_int(text, INT16_MIN, INT16_MAX); if (!v) return bad(); store_le16(b, static_cast<std::uint16_t>(static_cast<std::int16_t>(*v))); out.insert(out.end(), b, b + 2); break; }
        case VR::UL: { auto v = parse_uint(text, 0xFFFFFFFFu); if (!v) return bad(); store_le32(b, static_cast<std::uint32_t>(*v)); out.insert(out.end(), b, b + 4); break; }
        case VR::SL: { auto v = parse_int(text, INT32_MIN, INT32_MAX); if (!v) return bad(); store_le32(b, static_cast<std::uint32_t>(static_cast<std::int32_t>(*v))); out.insert(out.end(), b, b + 4); break; }
        case VR::UV: {
            auto v = parse_uint(text, UINT64_MAX); if (!v) return bad();
            store_le32(b, static_cast<std::uint32_t>(*v)); store_le32(b + 4, static_cast<std::uint32_t>(*v >> 32));
            out.insert(out.end(), b, b + 8); break;
        }
        case VR::SV: {
            auto v = parse_int(text, INT64_MIN, INT64_MAX); if (!v) return bad();
            const auto u = static_cast<std::uint64_t>(*v);
            store_le32(b, static_cast<std::uint32_t>(u)); store_le32(b + 4, static_cast<std::uint32_t>(u >> 32));
            out.insert(out.end(), b, b + 8); break;
        }
        case VR::FL: {
            float f = 0;
            if (is_json_string && text == "NaN") f = std::numeric_limits<float>::quiet_NaN();
            else if (is_json_string && text == "Infinity") f = std::numeric_limits<float>::infinity();
            else if (is_json_string && text == "-Infinity") f = -std::numeric_limits<float>::infinity();
            else { auto v = parse_float(text); if (!v) return bad(); f = *v; }
            std::uint32_t u = 0;
            std::memcpy(&u, &f, 4);
            store_le32(b, u);
            out.insert(out.end(), b, b + 4);
            break;
        }
        case VR::FD: {
            double d = 0;
            if (is_json_string && text == "NaN") d = std::numeric_limits<double>::quiet_NaN();
            else if (is_json_string && text == "Infinity") d = std::numeric_limits<double>::infinity();
            else if (is_json_string && text == "-Infinity") d = -std::numeric_limits<double>::infinity();
            else { auto v = parse_double(text); if (!v) return bad(); d = *v; }
            std::uint64_t u = 0;
            std::memcpy(&u, &d, 8);
            store_le32(b, static_cast<std::uint32_t>(u)); store_le32(b + 4, static_cast<std::uint32_t>(u >> 32));
            out.insert(out.end(), b, b + 8);
            break;
        }
        default: return Status(Errc::Internal, "not a numeric VR");
    }
    return Status::ok();
}

std::string number_text(VR vr, const std::uint8_t* p) {
    switch (vr) {
        case VR::US: return std::to_string(load_le16(p));
        case VR::SS: return std::to_string(static_cast<std::int16_t>(load_le16(p)));
        case VR::UL: return std::to_string(load_le32(p));
        case VR::SL: return std::to_string(static_cast<std::int32_t>(load_le32(p)));
        case VR::UV: return std::to_string(load_le64(p));
        case VR::SV: return std::to_string(static_cast<std::int64_t>(load_le64(p)));
        case VR::FL: { const std::uint32_t u = load_le32(p); float f; std::memcpy(&f, &u, 4); return format_float(f); }
        case VR::FD: { const std::uint64_t u = load_le64(p); double d; std::memcpy(&d, &u, 8); return format_double(d); }
        default: return std::string();
    }
}

bool number_needs_string(VR vr, const std::uint8_t* p) {
    constexpr std::uint64_t kMaxSafe = (1ull << 53) - 1;
    switch (vr) {
        case VR::UV: return load_le64(p) > kMaxSafe;
        case VR::SV: {
            const auto v = static_cast<std::int64_t>(load_le64(p));
            return v > static_cast<std::int64_t>(kMaxSafe) || v < -static_cast<std::int64_t>(kMaxSafe);
        }
        case VR::FL: { const std::uint32_t u = load_le32(p); float f; std::memcpy(&f, &u, 4); return !std::isfinite(f); }
        case VR::FD: { const std::uint64_t u = load_le64(p); double d; std::memcpy(&d, &u, 8); return !std::isfinite(d); }
        default: return false;
    }
}

}  // namespace siaara::web::detail
