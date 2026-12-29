#!/bin/bash
# Runs the examples against the simulator and checks what they print.
#   bash ci/smoke.sh                       every language
#   LANGS="python nodejs cpp" bash ci/smoke.sh   only these
set -u
cd "$(dirname "$0")/.."
LANGS="${LANGS:-python nodejs go java csharp cpp}"
ROOT="$PWD"
BUILD="$(mktemp -d)"
PORT=5600
FAILED=0
trap 'rm -rf "$BUILD"' EXIT

has() { case " $LANGS " in *" $1 "*) return 0;; *) return 1;; esac; }
fail() { echo "FAIL $1"; FAILED=1; }

# start <log file> <command...>: runs the command in its own process group, so that it can be stopped whole.
start() { local log="$1"; shift; setsid "$@" > "$log" 2>&1 & echo $!; }
stop() { kill -TERM -- "-$1" 2>/dev/null; wait "$1" 2>/dev/null; }
wait_for() {   # wait_for <log file> <text> <seconds>
    local i
    for ((i = 0; i < $3 * 5; i++)); do grep -q "$2" "$1" 2>/dev/null && return 0; sleep 0.2; done
    return 1
}

echo "== build"
has go && (cd go && go build -o "$BUILD/receiver-go" .) || true
has java && javac -d "$BUILD/java" java/Receiver.java || true
has cpp && g++ -std=c++17 -O2 -Wall -Wextra -o "$BUILD/receiver-cpp" cpp/receiver.cpp || true
if has csharp; then
    for project in receiver calendar-api workflow; do dotnet build "csharp/$project" -c Release -o "$BUILD/cs-$project" --nologo -v q > "$BUILD/dotnet-$project.log" 2>&1 || cat "$BUILD/dotnet-$project.log"; done
fi

receiver_command() {
    case "$1" in
        python) echo "python3 -u python/receiver.py";;
        nodejs) echo "node nodejs/receiver.js";;
        go) echo "$BUILD/receiver-go";;
        java) echo "java -cp $BUILD/java Receiver";;
        csharp) echo "dotnet $BUILD/cs-receiver/receiver.dll";;
        cpp) echo "$BUILD/receiver-cpp";;
    esac
}

echo "== receivers"
for language in python nodejs go java csharp cpp; do
    has "$language" || continue
    for mode in open blocked; do
        PORT=$((PORT + 1))
        log="$BUILD/receiver-$language-$mode.txt"
        extra=""; [ "$mode" = blocked ] && extra="203.0.113.7"
        pid=$(start "$log" $(receiver_command "$language") "$PORT" $extra)
        if ! wait_for "$log" listening 60; then fail "$language receiver did not start"; cat "$log"; stop "$pid"; continue; fi
        python3 simulator/simulator.py "127.0.0.1:$PORT" --once > /dev/null
        sleep 1.5
        stop "$pid"
        lines=$(grep -vc listening "$log")
        kinds=$(grep -v listening "$log" | awk '{print $3}' | tr '\n' ' ')
        if [ "$mode" = open ]; then
            [ "$kinds" = "heartbeat test sample sample sample sample value value duplicate duplicate " ] \
                && echo "PASS $language receiver: 10 messages in the expected order" \
                || { fail "$language receiver printed: $kinds"; cat "$log"; }
        else
            [ "$lines" = 0 ] && echo "PASS $language receiver drops a sender that is not on its list" \
                || { fail "$language receiver accepted a sender that is not on its list"; cat "$log"; }
        fi
    done
done

workflow_command() {
    case "$1" in
        python) echo "python3 -u $ROOT/python/workflow.py";;
        nodejs) echo "node $ROOT/nodejs/workflow.js";;
        csharp) echo "dotnet $BUILD/cs-workflow/workflow.dll";;
    esac
}
calendar_command() {
    case "$1" in
        python) echo "python3 $ROOT/python/calendar_api.py";;
        nodejs) echo "node $ROOT/nodejs/calendar_api.js";;
        csharp) echo "dotnet $BUILD/cs-calendar-api/calendar-api.dll";;
    esac
}

echo "== calendar API and workflow"
export TOXICTRADERS_EMAIL=someone@example.com TOXICTRADERS_PASSWORD=not-a-real-password
for language in python nodejs csharp; do
    has "$language" || continue
    PORT=$((PORT + 1)); API=$((PORT + 3000))
    export TOXICTRADERS_API="http://127.0.0.1:$API"
    simulator=$(start "$BUILD/simulator-$language.txt" python3 -u simulator/simulator.py "127.0.0.1:$PORT" --api "$API")
    wait_for "$BUILD/simulator-$language.txt" "mock calendar API" 20 || fail "simulator did not start"
    calendar=$($(calendar_command "$language") 2>&1)
    echo "$calendar" | grep -q "id=99001 forecast=0.3 previous=0.2 Example indicator A" && echo "$calendar" | grep -q "id=99002 forecast=none" && echo "$calendar" | grep -q "^2 releases$" \
        && echo "PASS $language calendar API: two releases, a missing forecast shown as none" \
        || { fail "$language calendar API"; echo "$calendar"; }
    work="$BUILD/work-$language"; mkdir -p "$work"
    log="$BUILD/workflow-$language.txt"
    pid=$(cd "$work" && start "$log" $(workflow_command "$language") "$PORT")
    wait_for "$log" "surprise=none" 60 || true      # the example release is sent a few seconds after the simulator starts
    sleep 1
    stop "$pid"; stop "$simulator"
    grep -q "value id=99001 value=0.5 forecast=0.3 surprise=0.2 from 127.0.0.1 Example indicator A" "$log" \
        && grep -q "value id=99002 value=-1.25 forecast=none surprise=none" "$log" && grep -q " duplicate id=99001 " "$log" \
        && grep -q ",99001,0.5,0.3,0.2,0.2,Example indicator A" "$work/values.csv" \
        && echo "PASS $language workflow: surprise, missing forecast, duplicate and log file" \
        || { fail "$language workflow"; cat "$log"; }
done

[ "$FAILED" = 0 ] && echo "all checks passed" || echo "some checks failed"
exit "$FAILED"
