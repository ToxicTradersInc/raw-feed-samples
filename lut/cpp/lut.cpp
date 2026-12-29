// LUT: the look-up table that turns the figures of one economic release into a trading signal
// (C++17, standard library only). The rules are described in ../README.md.
//
//     g++ -std=c++17 -O2 -o lut lut.cpp
//     ./lut --test ../tables/test-vectors.json
#include <cctype>
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <iostream>
#include <map>
#include <memory>
#include <optional>
#include <sstream>
#include <string>
#include <vector>

// ---- A small JSON reader: enough for LUT files. Objects keep the order of their keys. ----
struct Json {
    enum Kind { Null, Bool, Number, String, Array, Object } kind = Null;
    bool boolean = false;
    double number = 0;
    std::string text;
    std::vector<Json> items;
    std::vector<std::pair<std::string, Json>> members;

    const Json& operator[](const std::string& key) const {
        static const Json none;
        for (const auto& member : members) if (member.first == key) return member.second;
        return none;
    }
    double num(double fallback = 0) const { return kind == Number ? number : fallback; }
    bool flag() const { return kind == Bool && boolean; }
    std::string str(const std::string& fallback = "") const {
        if (kind == String) return text;
        if (kind == Number) {                       // an ID written as a number
            char buffer[32];
            std::snprintf(buffer, sizeof buffer, "%.0f", number);
            return buffer;
        }
        return fallback;
    }
};

class JsonReader {
public:
    explicit JsonReader(const std::string& source) : s(source) {}
    Json value() {
        space();
        Json out;
        const char c = s[at];
        if (c == '{') {
            out.kind = Json::Object;
            ++at; space();
            if (s[at] == '}') { ++at; return out; }
            for (;;) {
                space();
                std::string key = string();
                space(); ++at;                      // the colon
                Json member = value();
                out.members.emplace_back(std::move(key), std::move(member));
                space();
                if (s[at++] == '}') return out;     // otherwise a comma
            }
        }
        if (c == '[') {
            out.kind = Json::Array;
            ++at; space();
            if (s[at] == ']') { ++at; return out; }
            for (;;) {
                out.items.push_back(value());
                space();
                if (s[at++] == ']') return out;     // otherwise a comma
            }
        }
        if (c == '"') { out.kind = Json::String; out.text = string(); return out; }
        if (s.compare(at, 4, "true") == 0) { at += 4; out.kind = Json::Bool; out.boolean = true; return out; }
        if (s.compare(at, 5, "false") == 0) { at += 5; out.kind = Json::Bool; return out; }
        if (s.compare(at, 4, "null") == 0) { at += 4; return out; }
        const std::size_t start = at;
        while (at < s.size() && std::string("+-0123456789.eE").find(s[at]) != std::string::npos) ++at;
        out.kind = Json::Number;
        out.number = std::strtod(s.substr(start, at - start).c_str(), nullptr);
        return out;
    }
private:
    void space() { while (at < s.size() && std::isspace(static_cast<unsigned char>(s[at]))) ++at; }
    std::string string() {
        std::string out;
        ++at;                                       // the opening quote
        while (s[at] != '"') {
            char c = s[at++];
            if (c != '\\') { out += c; continue; }
            const char escaped = s[at++];
            switch (escaped) {
                case 'n': out += '\n'; break;
                case 't': out += '\t'; break;
                case 'r': out += '\r'; break;
                case 'u': out += '?'; at += 4; break;   // names in LUT files are plain text
                default: out += escaped;
            }
        }
        ++at;                                       // the closing quote
        return out;
    }
    const std::string& s;
    std::size_t at = 0;
};

static std::string lower_case(std::string text) {
    for (auto& c : text) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return text;
}

// ---- The LUT ----
// Grades: 0 none, 1 C conflict, 2 T test, 3 A aggressive, 4 N normal.
static int grade_of(const std::string& name) {
    const std::string key = lower_case(name);
    return key == "c" ? 1 : key == "t" ? 2 : key == "a" ? 3 : key == "n" ? 4 : 0;
}

struct Item {
    std::vector<std::string> ids;
    std::string name;
    bool is_main = true, buy_upper = true;
    double forecast = 0, scale = 1.0;
    double lower_n = 0, lower_a = 0, lower_t = 0, lower_c = 0, upper_c = 0, upper_t = 0, upper_a = 0, upper_n = 0;
};

// One figure after grading.
struct Leg {
    std::string id, name, code;                     // code: BuyT .. SellN; empty for C and for no grade
    bool is_main = true, is_buy = true;
    double forecast = 0, actual = 0, delta = 0;
    int grade = 0;
};

struct Group {
    std::string name, wait_mode = "all", outcome, code, detail;
    int event_id = 0, timeout_ms = 0;
    bool main_buy = false, main_sell = false;
    std::optional<double> started;
    std::vector<Item> items;
    std::vector<Leg> seen;                          // the latest figure of each item, in order of first arrival
};

class Lut {
public:
    explicit Lut(const Json& model) {
        const Json& meta = model["meta"];
        stop_on_no_trade = meta["stop_on_no_trade"].flag();
        disabled = meta["disabled"].flag();         // a muted file decides nothing
        fudge_eps = meta["fudge_eps"].num(1e-5);
        confirm_main_from = grade_of(meta["confirmation"]["main_from"].str("C"));
        confirm_secondary_from = grade_of(meta["confirmation"]["secondary_from"].str("NoTrade"));
        for (const auto& member : model["coefficients"].members) coefficients[member.first] = member.second.num(1.0);
        const int file_event = static_cast<int>(meta["event_id"].num());
        std::vector<Json> nodes = model["groups"].items;
        if (nodes.empty() && !model["items"].items.empty()) {
            // Old files list items at the top level: one group that waits for all of them.
            Json one;
            one.kind = Json::Object;
            Json name; name.kind = Json::String; name.text = "Items";
            one.members.emplace_back("name", name);
            one.members.emplace_back("timeout_ms", meta["collect_window_ms"]);
            one.members.emplace_back("items", model["items"]);
            nodes.push_back(one);
        }
        for (const Json& node : nodes) {
            Group group;
            group.name = node["name"].str();
            group.event_id = static_cast<int>(node["event_id"].num());
            if (group.event_id == 0) group.event_id = file_event;
            group.timeout_ms = static_cast<int>(node["timeout_ms"].num());
            group.wait_mode = lower_case(node["wait_mode"].str("all"));
            for (const Json& source : node["items"].items) {
                Item item;
                std::string id_text = source["ids"].str();
                if (id_text.empty()) id_text = source["id"].str();
                std::stringstream parts(id_text);
                for (std::string part; std::getline(parts, part, ',');) {
                    const auto first = part.find_first_not_of(" \t"), last = part.find_last_not_of(" \t");
                    if (first != std::string::npos) item.ids.push_back(part.substr(first, last - first + 1));
                }
                if (item.ids.empty()) continue;
                const Json& lower = source["thresholds"]["lower"];
                const Json& upper = source["thresholds"]["upper"];
                item.name = source["name"].str();
                item.forecast = source["forecast"].num();
                item.scale = source["scale"].num(1.0);
                item.is_main = lower_case(source["role"].str("main")) != "secondary";
                item.buy_upper = lower_case(source["buy_side"].str("upper")) != "lower";
                item.lower_n = lower["N"].num(); item.lower_a = lower["A"].num(); item.lower_t = lower["T"].num(); item.lower_c = lower["C"].num();
                item.upper_c = upper["C"].num(); item.upper_t = upper["T"].num(); item.upper_a = upper["A"].num(); item.upper_n = upper["N"].num();
                group.items.push_back(item);
            }
            groups.push_back(group);
        }
    }

    // One figure against its forecast: grade, direction and trade code.
    Leg grade(const Item& item, const std::string& raw_id, double value) const {
        Leg leg;
        leg.id = item.ids[0]; leg.name = item.name; leg.is_main = item.is_main; leg.forecast = item.forecast;
        const auto factor = coefficients.find(raw_id);
        leg.actual = value * item.scale * (factor == coefficients.end() ? 1.0 : factor->second);   // scale and coefficient apply to the figure only
        leg.delta = leg.actual - item.forecast;
        // A figure exactly on a threshold must count: 4.2 - 4.3 is -0.0999999999999996 in binary floating
        // point. The deviation is pushed away from the middle of the C corridor by a small epsilon.
        const double middle = (item.lower_c + item.upper_c) * 0.5;
        const double d = leg.delta + (leg.delta < middle ? -fudge_eps : fudge_eps);
        const int up = d >= item.upper_n ? 4 : d >= item.upper_a ? 3 : d >= item.upper_t ? 2 : d >= item.upper_c ? 1 : 0;
        const int down = d <= item.lower_n ? 4 : d <= item.lower_a ? 3 : d <= item.lower_t ? 2 : d <= item.lower_c ? 1 : 0;
        if (item.buy_upper) { if (up) leg.grade = up; else if (down) { leg.grade = down; leg.is_buy = false; } }
        else if (down) leg.grade = down;
        else if (up) { leg.grade = up; leg.is_buy = false; }
        static const char* letters[] = {"", "", "T", "A", "N"};
        if (leg.grade >= 2) leg.code = std::string(leg.is_buy ? "Buy" : "Sell") + letters[leg.grade];   // C never gives a trade code
        return leg;
    }

    // Feed one figure. Groups it closes get their outcome set.
    void submit(double at_ms, const std::string& raw_id, double value) {
        for (Group& group : groups) {
            if (disabled) break;
            const Item* item = nullptr;
            for (const Item& candidate : group.items) {
                for (const std::string& id : candidate.ids) if (id == raw_id) item = &candidate;
                if (item) break;
            }
            if (!group.outcome.empty() || !item) continue;
            if (group.started && group.timeout_ms > 0 && at_ms > *group.started + group.timeout_ms) {
                finish(group, "Timeout");           // the timer fired before this figure arrived
                continue;
            }
            if (!group.started && group.timeout_ms > 0) group.started = at_ms;   // the timer starts with the first figure of the group
            const Leg leg = grade(*item, raw_id, value);
            bool replaced = false;
            for (Leg& earlier : group.seen) if (earlier.id == leg.id) { earlier = leg; replaced = true; }   // a repeated figure replaces the earlier one
            if (!replaced) group.seen.push_back(leg);
            if (leg.is_main && leg.grade >= 1) {    // ... but a direction once shown is remembered
                if (leg.is_buy) group.main_buy = true; else group.main_sell = true;
            }
            if (stop_on_no_trade && leg.grade < (leg.is_main ? confirm_main_from : confirm_secondary_from)) {
                finish(group, "NoTrade", "", "below the confirmation grade");
                continue;
            }
            decide(group);
        }
    }

    // Call regularly. Closes every group whose timer has run out.
    void tick(double at_ms) {
        for (Group& group : groups) {
            if (disabled) break;
            if (group.outcome.empty() && group.started && at_ms > *group.started + group.timeout_ms) finish(group, "Timeout");
        }
    }

    // One label for the whole file: the strongest trade, else Conflict, else Timeout, else NoTrade.
    std::string summary() const {
        const std::string order = "TAN";
        std::string best;
        for (const Group& group : groups) {
            if (group.outcome == "Trade" && (best.empty() || order.find(group.code.back()) > order.find(best.back()))) best = group.code;
        }
        if (!best.empty()) return best;
        for (const char* outcome : {"Conflict", "Timeout", "NoTrade"}) {
            for (const Group& group : groups) if (group.outcome == outcome) return outcome;
        }
        return "";
    }

    std::vector<Group> groups;

private:
    void finish(Group& group, const std::string& outcome, const std::string& code = "", const std::string& detail = "") {
        group.outcome = outcome; group.code = code; group.detail = detail;
    }

    void decide(Group& group) {
        const Leg* best = nullptr;
        std::size_t main_seen = 0, need_main = 0;
        for (const Item& item : group.items) if (item.is_main) ++need_main;
        for (const Leg& leg : group.seen) {
            if (!leg.is_main) continue;
            ++main_seen;
            if (!leg.code.empty() && (!best || leg.grade > best->grade)) best = &leg;
        }
        if (group.main_buy && group.main_sell) return finish(group, "Conflict", "", "main items disagree");   // a C direction counts
        if (best) {
            for (const Leg& leg : group.seen) {     // a secondary item with a trade code against the main one
                if (!leg.is_main && !leg.code.empty() && leg.is_buy != best->is_buy) {
                    return finish(group, "Conflict", "", leg.id + ":" + leg.code + " against main " + best->id + ":" + best->code);
                }
            }
            if (group.wait_mode == "prn" && best->grade == 4) return finish(group, "Trade", best->code);   // PRN: N does not wait for the rest
            if (group.wait_mode == "pra" && best->grade >= 3) return finish(group, "Trade", best->code);   // PRA: A or N does not wait
        }
        if (group.seen.size() == group.items.size()) {   // every item of the group has arrived
            if (best) return finish(group, "Trade", best->code);
            return finish(group, "NoTrade");
        }
        if (stop_on_no_trade && main_seen == need_main && !best) finish(group, "NoTrade", "", "no main item is tradable");
    }

    std::map<std::string, double> coefficients;
    bool stop_on_no_trade = false, disabled = false;
    double fudge_eps = 1e-5;
    int confirm_main_from = 1, confirm_secondary_from = 0;
};

int main(int argc, char* argv[]) {
    if (argc != 3 || std::string(argv[1]) != "--test") {
        std::fprintf(stderr, "usage: lut --test <test-vectors.json>\n");
        return 1;
    }
    std::ifstream file(argv[2]);
    std::stringstream buffer;
    buffer << file.rdbuf();
    const std::string text = buffer.str();
    const Json data = JsonReader(text).value();
    int failed = 0;
    const auto& cases = data["cases"].items;
    for (const Json& test : cases) {
        Lut lut(data["tables"][test["table"].str()]);
        for (const Json& step : test["steps"].items) {
            if (step["tick"].flag()) lut.tick(step["at_ms"].num());
            else lut.submit(step["at_ms"].num(), step["id"].str(), step["value"].num());
        }
        const auto& expect = test["expect"].items;
        bool same = expect.size() == lut.groups.size() && test["summary"].str() == lut.summary();
        std::string shown;
        for (std::size_t i = 0; i < lut.groups.size(); ++i) {
            const Group& group = lut.groups[i];
            if (same) same = expect[i]["group"].str() == group.name && expect[i]["outcome"].str() == group.outcome && expect[i]["code"].str() == group.code;
            shown += (i ? "; " : "") + group.name + "=" + (!group.code.empty() ? group.code : !group.outcome.empty() ? group.outcome : "open");
        }
        if (!same) ++failed;
        std::cout << (same ? "PASS " : "FAIL ") << test["name"].str() << ": " << shown << " -> " << lut.summary() << "\n";
    }
    std::cout << cases.size() - failed << " of " << cases.size() << " scenarios passed\n";
    return failed ? 1 : 0;
}
