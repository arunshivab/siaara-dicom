// SIAARA DICOM Toolkit - options shared by the DICOM JSON (PS3.18 Annex F) and Native DICOM
// Model XML (PS3.19 Annex A) encoders, plus value helpers used by both.
#pragma once

#include <cstdint>
#include <functional>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

#include "charset/charset.hpp"
#include "core/dataset.hpp"
#include "core/status.hpp"
#include "web/json.hpp"
#include "web/xml.hpp"

namespace siaara::web {

// Location of an element inside a data set: tag, then (item index, tag) pairs for nested ones.
using ElementPath = std::vector<std::uint32_t>;

struct BulkReference {
    ElementPath path;
    VR vr = VR::None;
    std::string uri;  // BulkDataURI (JSON) or BulkData uri / "uuid:<uuid>" (XML)
};

enum class PersonNameUnfit { Encode, Error };
enum class UndecodableText { Encode, Replace };

struct ModelWriteOptions {
    // Called for every non-sequence element; returning a URI writes BulkDataURI (JSON) or
    // <BulkData uri=...> (XML) instead of the value. Default: every value inline.
    std::function<std::optional<std::string>(const Element&, const ElementPath&)> bulk_data_uri;
    // DS and IS values are always written as JSON strings (PS3.18 F.2.3 allows either). By
    // default they are numbers, except where a JSON number could lose information: values that
    // are not JSON number tokens ("+1", ".5", "007"), IS beyond +-(2^53-1) and DS with more than
    // 15 significant digits are written as strings so their exact text is kept.
    bool numbers_as_strings = false;
    // Encapsulated pixel data without a bulk data URI is written inline as its encapsulated
    // byte stream (items + sequence delimiter, PS3.5 A.4). When false it is an error.
    bool inline_encapsulated = true;
    // Text that cannot be converted to UTF-8 from its Specific Character Set is an error
    // (Errc::Unsupported). When false, undecodable_text below decides.
    bool strict_charset = false;
    // D1 (14 Dec 2026), when strict_charset is false: a text value with bytes that are not
    // characters of its character set (or, in XML, that decodes to characters XML 1.0 cannot
    // carry: C0 controls other than TAB, LF and CR, U+FFFE, U+FFFF) has no exact JSON / XML text
    // form. Encode (default): the attribute is written with vr UN and its exact bytes as
    // InlineBinary, as for a Person Name that does not fit, so nothing is lost and a read back
    // keeps the bytes. Replace: the text is written with U+FFFD for each such byte (the value is
    // then changed; the behaviour before 0.1.0's D1).
    UndecodableText undecodable_text = UndecodableText::Encode;
    // XML: keyword="..." on public attributes, and on private attributes whose Private Creator and
    // element the private dictionary knows (docs/PRIVATE_DICTIONARY.md).
    bool xml_keywords = true;
    // JSON: adds "keyword" and "name" members to private attributes the private dictionary knows.
    // Off by default: they are not members of the PS3.18 F.2 attribute object (readers that follow
    // PS3.18 ignore them; SIAARA's own JSON reader does).
    bool json_private_names = false;
    // A PN value with more than three component groups ('='), or (XML) a group with more than
    // five components ('^'), has no PS3.18 F.2.2 / PS3.19 A.1 form that reads back as the same
    // value. Encode (default): the attribute is written with vr UN and its exact bytes as
    // InlineBinary. Error: the write fails with Errc::Malformed naming the tag.
    PersonNameUnfit person_name_unfit = PersonNameUnfit::Encode;
    std::uint32_t max_depth = 64;   // sequence nesting
};

struct ModelReadOptions {
    // A text nesting limit (max_depth) of 0 here, the default, is derived from max_depth below:
    // DICOM JSON uses 3 levels per sequence nesting (attribute, Value array, item object), DICOM
    // XML 2 (DicomAttribute, Item), plus a few for the root (PARSE-20).
    json::ParseLimits json_limits = [] {
        json::ParseLimits l;
        l.max_depth = 0;
        return l;
    }();
    xml::ParseLimits xml_limits = [] {
        xml::ParseLimits l;
        l.max_depth = 0;
        return l;
    }();
    std::uint32_t max_depth = 64;                     // sequence nesting
    std::uint64_t max_value_bytes = 1ull << 31;       // one element's value
    std::uint64_t max_elements = 10'000'000;          // whole document
    // Resolves a BulkDataURI. When unset (or when it returns NotFound), the element is created
    // with an empty value and listed in `unresolved` (if given).
    std::function<Result<Bytes>(std::string_view uri, Tag tag, VR vr)> resolve_bulk_data;
    std::vector<BulkReference>* unresolved = nullptr;
    // JSON/XML text is UTF-8. When any value is non-ASCII and the top-level Specific Character
    // Set is not ISO_IR 192, it is set to "ISO_IR 192" so the data set stays self-consistent.
    // The same holds for a sequence item with its own (0008,0005) whose text (or that of items
    // inheriting from it) is non-ASCII (T-4); an item whose text is all ASCII keeps its term.
    bool set_utf8_charset = true;
    // An InlineBinary Pixel Data (7FE0,0010) value that is a complete encapsulated stream
    // (items + sequence delimiter) is turned back into fragments.
    bool detect_encapsulated = true;
    // An InlineBinary value with vr UN on a standard (non-private) tag whose dictionary entry has
    // exactly one VR (not SQ) gets that VR back; the bytes are unchanged. This is how SIAARA's
    // writers carry a value that has no PS3.18 / PS3.19 form (a PN with a fourth component group).
    // When false, such an element stays UN.
    bool un_to_dictionary_vr = true;
};

namespace detail {

// The character set in force for a data set, as the core character-set decoder parses it
// (T-3, Arun 13 Dec: every Specific Character Set of the standard, ISO 2022 code extensions
// included, decodes as siaara_dataset_get_utf8 does).
struct Charset {
    charset::CharacterSet set;  // default repertoire unless the data set says otherwise
};

// The data set's own (0008,0005), else what it inherits (the enclosing data set's, or the value
// the item carries from it), else `inherited`.
Charset charset_of(const Dataset& ds, const Charset& inherited);
bool vr_is_charset_text(VR vr) noexcept;
// Splits a string value into its values (single value for LT/ST/UT/UR), trimmed per VR. Text in
// another character set than UTF-8 or ASCII must be decoded first (decode_value): a multi-byte
// character can contain a '\\', '^' or '=' byte.
std::vector<std::string_view> split_values(std::string_view raw, VR vr);
// Decodes a whole element value to UTF-8 with the core decoder: in the data set's character set
// for SH, LO, ST, LT, UC, UT and PN, in the default repertoire for the other string VRs. Bytes
// that are not characters of that set become U+FFFD; with `strict`, the function returns false
// instead. Delimiters come out only where the bytes held real delimiters, so the result can be
// split on '\\', '=' and '^'.
bool decode_value(std::string_view raw, VR vr, const Charset& cs, bool strict, std::string& out);
// True for the VRs written as JSON / XML text (character string VRs other than PN groups' own
// handling: AE AS CS DA DS DT IS LO LT PN SH ST TM UC UI UR UT).
bool vr_is_text(VR vr) noexcept;
// D1: true when the value of a text VR has no exact text form: decoding it replaces a byte, or
// (for_xml) it decodes to a character XML 1.0 cannot carry.
bool text_has_no_exact_form(std::string_view raw, VR vr, const Charset& cs, bool for_xml);
// DS/IS value to JSON: true if it should be a number token.
bool number_is_safe(std::string_view v, VR vr) noexcept;
// Shortest text that reads back to the same float / double ("NaN", "Infinity", "-Infinity" for
// non-finite values).
std::string format_double(double v);
std::string format_float(float v);
// Locale-independent, correctly rounded decimal to binary conversion of a JSON number token.
std::optional<double> parse_double(std::string_view s);
std::optional<float> parse_float(std::string_view s);
// Exact integer from a JSON number token ("12", "-3", "1e3", "5.0"); nullopt if not integral or
// outside [min, max].
std::optional<std::int64_t> parse_int(std::string_view s, std::int64_t min, std::int64_t max);
std::optional<std::uint64_t> parse_uint(std::string_view s, std::uint64_t max);
// Encapsulated pixel data as a PS3.5 A.4 byte stream, and back.
Status encapsulated_stream(const Element& e, std::vector<std::uint8_t>& out);
bool parse_encapsulated_stream(const std::vector<std::uint8_t>& data, std::vector<Bytes>& fragments);
std::string tag_hex(Tag t);
std::optional<Tag> parse_tag_hex(std::string_view s) noexcept;
Bytes to_bytes(std::vector<std::uint8_t>&& v);
Bytes to_bytes(std::string&& s);
bool is_ascii(std::string_view s) noexcept;
// True when every value of a PN attribute has at most max_groups component groups and each group
// at most max_components components (0: not checked).
bool person_name_fits(std::string_view raw, std::size_t max_groups, std::size_t max_components);
// The dictionary VR for a UN value on a standard tag (see
// ModelReadOptions::un_to_dictionary_vr), or VR::UN when there is no single fitting VR.
VR dictionary_vr_for_un(Tag tag, std::span<const std::uint8_t> bytes) noexcept;
// "(gggg,eeee)" for messages.
std::string tag_text(Tag tag);
// Applies the ISO_IR 192 rule of ModelReadOptions::set_utf8_charset.
void apply_utf8_charset(Dataset& ds, bool any_non_ascii);
// Encodes one numeric binary value (US, SS, UL, SL, SV, UV, FL, FD) from text. Appends LE bytes.
Status encode_number(VR vr, std::string_view text, bool is_json_string, std::vector<std::uint8_t>& out);
// Decodes value `i` of a numeric binary VR as text (shortest round trip for floats).
std::string number_text(VR vr, const std::uint8_t* p);
// True when the element's numeric binary value would be a JSON string ("NaN", big SV/UV).
bool number_needs_string(VR vr, const std::uint8_t* p);

}  // namespace detail

}  // namespace siaara::web
