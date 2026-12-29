// LUT: the look-up table that turns the figures of one economic release into a trading signal
// (Java 11 or later, standard library only). The rules are described in ../README.md.
//
//     java Lut.java --test ../tables/test-vectors.json

import java.nio.file.Files;
import java.nio.file.Paths;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

public class Lut {
    // Grades: 0 none, 1 C conflict, 2 T test, 3 A aggressive, 4 N normal.
    static final Map<String, Integer> GRADES = Map.of("", 0, "notrade", 0, "none", 0, "c", 1, "t", 2, "a", 3, "n", 4);
    static final String[] LETTERS = {"", "", "T", "A", "N"};

    static class Item {
        List<String> ids = new ArrayList<>();
        String name = "";
        boolean isMain = true, buyUpper = true;
        double forecast, scale = 1.0;
        double lowerN, lowerA, lowerT, lowerC, upperC, upperT, upperA, upperN;
    }

    /** One figure after grading. */
    static class Leg {
        String id, name, code;      // code: BuyT .. SellN, null for C and for no grade
        boolean isMain, isBuy;
        double forecast, actual, delta;
        int grade;
    }

    static class Group {
        String name = "", waitMode = "all", outcome, code, detail = "";
        int eventId, timeoutMs;
        boolean mainBuy, mainSell;
        Double started;
        List<Item> items = new ArrayList<>();
        Map<String, Leg> seen = new LinkedHashMap<>();   // canonical ID -> the latest figure, in order of arrival
    }

    final List<Group> groups = new ArrayList<>();
    private final Map<String, Double> coefficients = new LinkedHashMap<>();
    private final boolean stopOnNoTrade, disabled;
    private final double fudgeEps;
    private final int confirmMainFrom, confirmSecondaryFrom;

    @SuppressWarnings("unchecked")
    static Map<String, Object> object(Object value) { return value instanceof Map ? (Map<String, Object>) value : Map.of(); }
    @SuppressWarnings("unchecked")
    static List<Object> list(Object value) { return value instanceof List ? (List<Object>) value : List.of(); }
    static double num(Object value, double fallback) { return value instanceof Double ? (Double) value : fallback; }
    static boolean flag(Object value) { return Boolean.TRUE.equals(value); }
    static String text(Object value, String fallback) {
        if (value instanceof String) return (String) value;
        if (value instanceof Double) {
            double number = (Double) value;
            return number == Math.rint(number) ? String.valueOf((long) number) : String.valueOf(number);
        }
        return fallback;
    }

    Lut(Map<String, Object> model) {
        Map<String, Object> meta = object(model.get("meta")), confirmation = object(meta.get("confirmation"));
        stopOnNoTrade = flag(meta.get("stop_on_no_trade"));
        disabled = flag(meta.get("disabled"));              // a muted file decides nothing
        fudgeEps = num(meta.get("fudge_eps"), 1e-5);
        confirmMainFrom = GRADES.get(text(confirmation.get("main_from"), "C").toLowerCase());
        confirmSecondaryFrom = GRADES.get(text(confirmation.get("secondary_from"), "NoTrade").toLowerCase());
        object(model.get("coefficients")).forEach((key, value) -> coefficients.put(key, num(value, 1.0)));
        List<Object> nodes = new ArrayList<>(list(model.get("groups")));
        if (nodes.isEmpty() && !list(model.get("items")).isEmpty()) {
            // Old files list items at the top level: one group that waits for all of them.
            Map<String, Object> one = new LinkedHashMap<>();
            one.put("name", "Items");
            one.put("timeout_ms", num(meta.get("collect_window_ms"), 0));
            one.put("items", model.get("items"));
            nodes.add(one);
        }
        for (Object raw : nodes) {
            Map<String, Object> node = object(raw);
            Group group = new Group();
            group.name = text(node.get("name"), "");
            group.eventId = (int) num(node.get("event_id"), 0);
            if (group.eventId == 0) group.eventId = (int) num(meta.get("event_id"), 0);
            group.timeoutMs = (int) num(node.get("timeout_ms"), 0);
            group.waitMode = text(node.get("wait_mode"), "all").toLowerCase();
            for (Object rawItem : list(node.get("items"))) {
                Map<String, Object> source = object(rawItem);
                Item item = new Item();
                String idText = text(source.get("ids"), "");
                if (idText.isEmpty()) idText = text(source.get("id"), "");
                for (String part : idText.split(",")) if (!part.trim().isEmpty()) item.ids.add(part.trim());
                if (item.ids.isEmpty()) continue;
                Map<String, Object> thresholds = object(source.get("thresholds"));
                Map<String, Object> lower = object(thresholds.get("lower")), upper = object(thresholds.get("upper"));
                item.name = text(source.get("name"), "");
                item.forecast = num(source.get("forecast"), 0);
                item.scale = num(source.get("scale"), 1.0);
                item.isMain = !text(source.get("role"), "main").equalsIgnoreCase("secondary");
                item.buyUpper = !text(source.get("buy_side"), "upper").equalsIgnoreCase("lower");
                item.lowerN = num(lower.get("N"), 0); item.lowerA = num(lower.get("A"), 0); item.lowerT = num(lower.get("T"), 0); item.lowerC = num(lower.get("C"), 0);
                item.upperC = num(upper.get("C"), 0); item.upperT = num(upper.get("T"), 0); item.upperA = num(upper.get("A"), 0); item.upperN = num(upper.get("N"), 0);
                group.items.add(item);
            }
            groups.add(group);
        }
    }

    /** One figure against its forecast: grade, direction and trade code. */
    Leg grade(Item item, String rawId, double value) {
        Leg leg = new Leg();
        leg.id = item.ids.get(0); leg.name = item.name; leg.isMain = item.isMain; leg.forecast = item.forecast;
        leg.actual = value * item.scale * coefficients.getOrDefault(rawId, 1.0);   // scale and coefficient apply to the figure only
        leg.delta = leg.actual - item.forecast;
        // A figure exactly on a threshold must count: 4.2 - 4.3 is -0.0999999999999996 in binary floating
        // point. The deviation is pushed away from the middle of the C corridor by a small epsilon.
        double middle = (item.lowerC + item.upperC) * 0.5;
        double d = leg.delta + (leg.delta < middle ? -fudgeEps : fudgeEps);
        int up = d >= item.upperN ? 4 : d >= item.upperA ? 3 : d >= item.upperT ? 2 : d >= item.upperC ? 1 : 0;
        int down = d <= item.lowerN ? 4 : d <= item.lowerA ? 3 : d <= item.lowerT ? 2 : d <= item.lowerC ? 1 : 0;
        leg.isBuy = true;
        if (item.buyUpper) { if (up > 0) leg.grade = up; else if (down > 0) { leg.grade = down; leg.isBuy = false; } }
        else if (down > 0) leg.grade = down;
        else if (up > 0) { leg.grade = up; leg.isBuy = false; }
        leg.code = leg.grade >= 2 ? (leg.isBuy ? "Buy" : "Sell") + LETTERS[leg.grade] : null;   // C never gives a trade code
        return leg;
    }

    /** Feed one figure. Returns the groups this figure closed. */
    List<Group> submit(double atMs, String rawId, double value) {
        List<Group> closed = new ArrayList<>();
        for (Group group : groups) {
            if (disabled) break;
            Item item = null;
            for (Item candidate : group.items) if (candidate.ids.contains(rawId)) { item = candidate; break; }
            if (group.outcome != null || item == null) continue;
            if (group.started != null && group.timeoutMs > 0 && atMs > group.started + group.timeoutMs) {
                closed.add(finish(group, "Timeout", null, ""));     // the timer fired before this figure arrived
                continue;
            }
            if (group.started == null && group.timeoutMs > 0) group.started = atMs;   // the timer starts with the first figure of the group
            Leg leg = grade(item, rawId, value);
            group.seen.put(leg.id, leg);                            // a repeated figure replaces the earlier one
            if (leg.isMain && leg.grade >= 1) {                     // ... but a direction once shown is remembered
                if (leg.isBuy) group.mainBuy = true; else group.mainSell = true;
            }
            if (stopOnNoTrade && leg.grade < (leg.isMain ? confirmMainFrom : confirmSecondaryFrom)) {
                closed.add(finish(group, "NoTrade", null, "below the confirmation grade"));
                continue;
            }
            if (decide(group)) closed.add(group);
        }
        return closed;
    }

    /** Call regularly. Closes every group whose timer has run out. */
    List<Group> tick(double atMs) {
        List<Group> closed = new ArrayList<>();
        for (Group group : groups) {
            if (disabled) break;
            if (group.outcome == null && group.started != null && atMs > group.started + group.timeoutMs) closed.add(finish(group, "Timeout", null, ""));
        }
        return closed;
    }

    private Group finish(Group group, String outcome, String code, String detail) {
        group.outcome = outcome; group.code = code; group.detail = detail;
        return group;
    }

    private boolean decide(Group group) {
        Leg best = null;
        int mainSeen = 0, needMain = 0;
        for (Item item : group.items) if (item.isMain) needMain++;
        for (Leg leg : group.seen.values()) {
            if (!leg.isMain) continue;
            mainSeen++;
            if (leg.code != null && (best == null || leg.grade > best.grade)) best = leg;
        }
        if (group.mainBuy && group.mainSell) { finish(group, "Conflict", null, "main items disagree"); return true; }   // a C direction counts
        if (best != null) {
            for (Leg leg : group.seen.values()) {                   // a secondary item with a trade code against the main one
                if (!leg.isMain && leg.code != null && leg.isBuy != best.isBuy) {
                    finish(group, "Conflict", null, leg.id + ":" + leg.code + " against main " + best.id + ":" + best.code);
                    return true;
                }
            }
            if (group.waitMode.equals("prn") && best.grade == 4) { finish(group, "Trade", best.code, ""); return true; }   // PRN: N does not wait for the rest
            if (group.waitMode.equals("pra") && best.grade >= 3) { finish(group, "Trade", best.code, ""); return true; }   // PRA: A or N does not wait
        }
        if (group.seen.size() == group.items.size()) {              // every item of the group has arrived
            if (best != null) finish(group, "Trade", best.code, ""); else finish(group, "NoTrade", null, "");
            return true;
        }
        if (stopOnNoTrade && mainSeen == needMain && best == null) { finish(group, "NoTrade", null, "no main item is tradable"); return true; }
        return false;
    }

    /** One label for the whole file: the strongest trade, else Conflict, else Timeout, else NoTrade. */
    String summary() {
        String best = null;
        for (Group group : groups) {
            if ("Trade".equals(group.outcome) && (best == null || "TAN".indexOf(group.code.charAt(group.code.length() - 1)) > "TAN".indexOf(best.charAt(best.length() - 1)))) {
                best = group.code;
            }
        }
        if (best != null) return best;
        for (String outcome : new String[] {"Conflict", "Timeout", "NoTrade"}) {
            for (Group group : groups) if (outcome.equals(group.outcome)) return outcome;
        }
        return null;
    }

    /** A small JSON reader: objects become maps, arrays lists, numbers doubles. Enough for LUT files. */
    static class Json {
        private final String text;
        private int at;
        Json(String text) { this.text = text; }
        static Object parse(String text) { return new Json(text).value(); }
        private void space() { while (at < text.length() && Character.isWhitespace(text.charAt(at))) at++; }
        private Object value() {
            space();
            char c = text.charAt(at);
            if (c == '{') {
                Map<String, Object> map = new LinkedHashMap<>();
                at++; space();
                if (text.charAt(at) == '}') { at++; return map; }
                while (true) {
                    space();
                    String key = string();
                    space(); at++;                                  // the colon
                    map.put(key, value());
                    space();
                    if (text.charAt(at++) == '}') return map;       // otherwise a comma
                }
            }
            if (c == '[') {
                List<Object> items = new ArrayList<>();
                at++; space();
                if (text.charAt(at) == ']') { at++; return items; }
                while (true) {
                    items.add(value());
                    space();
                    if (text.charAt(at++) == ']') return items;     // otherwise a comma
                }
            }
            if (c == '"') return string();
            if (text.startsWith("true", at)) { at += 4; return Boolean.TRUE; }
            if (text.startsWith("false", at)) { at += 5; return Boolean.FALSE; }
            if (text.startsWith("null", at)) { at += 4; return null; }
            int start = at;
            while (at < text.length() && "+-0123456789.eE".indexOf(text.charAt(at)) >= 0) at++;
            return Double.parseDouble(text.substring(start, at));
        }
        private String string() {
            StringBuilder out = new StringBuilder();
            at++;                                                   // the opening quote
            while (text.charAt(at) != '"') {
                char c = text.charAt(at++);
                if (c != '\\') { out.append(c); continue; }
                char escaped = text.charAt(at++);
                switch (escaped) {
                    case 'n': out.append('\n'); break;
                    case 't': out.append('\t'); break;
                    case 'r': out.append('\r'); break;
                    case 'b': out.append('\b'); break;
                    case 'f': out.append('\f'); break;
                    case 'u': out.append((char) Integer.parseInt(text.substring(at, at + 4), 16)); at += 4; break;
                    default: out.append(escaped);
                }
            }
            at++;                                                   // the closing quote
            return out.toString();
        }
    }

    public static void main(String[] args) throws Exception {
        if (args.length != 2 || !args[0].equals("--test")) {
            System.err.println("usage: Lut --test <test-vectors.json>");
            System.exit(1);
        }
        Map<String, Object> data = object(Json.parse(new String(Files.readAllBytes(Paths.get(args[1])), "UTF-8")));
        List<Object> cases = list(data.get("cases"));
        int failed = 0;
        for (Object rawCase : cases) {
            Map<String, Object> test = object(rawCase);
            Lut lut = new Lut(object(object(data.get("tables")).get(text(test.get("table"), ""))));
            for (Object rawStep : list(test.get("steps"))) {
                Map<String, Object> step = object(rawStep);
                if (flag(step.get("tick"))) lut.tick(num(step.get("at_ms"), 0));
                else lut.submit(num(step.get("at_ms"), 0), text(step.get("id"), ""), num(step.get("value"), 0));
            }
            List<Object> expect = list(test.get("expect"));
            boolean same = expect.size() == lut.groups.size() && java.util.Objects.equals(test.get("summary"), lut.summary());
            List<String> shown = new ArrayList<>();
            for (int i = 0; i < lut.groups.size(); i++) {
                Group group = lut.groups.get(i);
                if (same) {
                    Map<String, Object> want = object(expect.get(i));
                    same = group.name.equals(want.get("group")) && java.util.Objects.equals(want.get("outcome"), group.outcome)
                        && java.util.Objects.equals(want.get("code"), group.code);
                }
                shown.add(group.name + "=" + (group.code != null ? group.code : group.outcome));
            }
            if (!same) failed++;
            System.out.println((same ? "PASS " : "FAIL ") + test.get("name") + ": " + String.join("; ", shown) + " -> " + lut.summary());
        }
        System.out.println((cases.size() - failed) + " of " + cases.size() + " scenarios passed");
        System.exit(failed > 0 ? 1 : 0);
    }
}
