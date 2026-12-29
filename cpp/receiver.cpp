// ToxicTraders Raw Feed receiver example (C++17, Linux and macOS, little-endian host).
//
//     g++ -std=c++17 -O2 -o receiver receiver.cpp
//     ./receiver 5000                    listen on UDP port 5000
//     ./receiver 5000 203.0.113.7 ...    accept datagrams only from these sender addresses
#include <arpa/inet.h>
#include <sys/socket.h>
#include <unistd.h>

#include <charconv>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <ctime>
#include <map>
#include <set>
#include <string>
#include <utility>

namespace {
constexpr std::uint32_t kHeartbeat = 2000000001;      // value: Unix time of sending, in seconds
constexpr std::uint32_t kTestMessage = 2000000002;    // value: the test number shown in your account
constexpr std::uint32_t kSampleFirst = 2000000101;    // sample release of the integration test
constexpr std::uint32_t kSampleLast = 2000000104;
constexpr std::uint32_t kReservedFirst = 2000000000;
constexpr std::uint32_t kReservedLast = 2000999999;
constexpr double kDuplicateWindow = 60.0;             // seconds: the same value again is a duplicate

// Your logic goes here. Called once per release value; duplicates never reach it.
void on_value(std::uint32_t /*indicator_id*/, double /*value*/) {}
}  // namespace

int main(int argc, char* argv[]) {
    if (argc < 2) {
        std::fprintf(stderr, "usage: receiver <port> [allowed sender IPv4 ...]\n");
        return 1;
    }
    const int port = std::atoi(argv[1]);
    std::set<std::string> allowed(argv + 2, argv + argc);

    const int fd = socket(AF_INET, SOCK_DGRAM, 0);
    sockaddr_in address{};
    address.sin_family = AF_INET;
    address.sin_addr.s_addr = htonl(INADDR_ANY);
    address.sin_port = htons(static_cast<std::uint16_t>(port));
    if (fd < 0 || bind(fd, reinterpret_cast<sockaddr*>(&address), sizeof address) != 0) {
        std::perror("bind");
        return 1;
    }
    std::printf("listening on UDP port %d\n", port);
    std::fflush(stdout);
    std::map<std::pair<std::uint32_t, std::uint64_t>, double> seen;   // first copy of each value

    unsigned char buffer[64];
    for (;;) {
        sockaddr_in from{};
        socklen_t from_size = sizeof from;
        const ssize_t n = recvfrom(fd, buffer, sizeof buffer, 0, reinterpret_cast<sockaddr*>(&from), &from_size);
        const auto clock = std::chrono::system_clock::now();
        const double now = std::chrono::duration<double>(clock.time_since_epoch()).count();
        char sender[INET_ADDRSTRLEN] = "";
        inet_ntop(AF_INET, &from.sin_addr, sender, sizeof sender);
        if (n != 12 || (!allowed.empty() && allowed.count(sender) == 0)) {
            continue;   // not a feed message, or not from an agreed sender
        }
        std::uint32_t indicator_id;
        std::uint64_t bits;
        double value;
        std::memcpy(&indicator_id, buffer, 4);
        std::memcpy(&bits, buffer + 4, 8);
        std::memcpy(&value, buffer + 4, 8);

        char kind[48];
        if (indicator_id == kHeartbeat) {
            std::snprintf(kind, sizeof kind, "heartbeat delay_ms=%.1f", (now - value) * 1000);
        } else if (indicator_id == kTestMessage) {
            std::snprintf(kind, sizeof kind, "test");
        } else if (indicator_id >= kSampleFirst && indicator_id <= kSampleLast) {
            std::snprintf(kind, sizeof kind, "sample");
        } else if (indicator_id >= kReservedFirst && indicator_id <= kReservedLast) {
            std::snprintf(kind, sizeof kind, "reserved");
        } else {
            const auto key = std::make_pair(indicator_id, bits);
            const auto first = seen.find(key);
            if (first != seen.end() && now - first->second < kDuplicateWindow) {
                std::snprintf(kind, sizeof kind, "duplicate");
            } else {
                seen[key] = now;
                std::snprintf(kind, sizeof kind, "value");
                on_value(indicator_id, value);
            }
        }
        const std::time_t seconds = static_cast<std::time_t>(now);
        std::tm utc{};
        gmtime_r(&seconds, &utc);
        char stamp[16];
        std::strftime(stamp, sizeof stamp, "%H:%M:%S", &utc);
        char number[32] = "";
        std::to_chars(number, number + sizeof number - 1, value);   // shortest text that reads back as the same double
        std::printf("%s.%03d %s %s id=%u value=%s\n", stamp, static_cast<int>((now - seconds) * 1000), sender, kind,
                    indicator_id, number);
        std::fflush(stdout);
    }
}
