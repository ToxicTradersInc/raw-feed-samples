// ToxicTraders Raw Feed receiver example (Java 11 or later, standard library only).
//
//     java Receiver.java 5000                    listen on UDP port 5000
//     java Receiver.java 5000 203.0.113.7 ...    accept datagrams only from these sender addresses

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetSocketAddress;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.time.Instant;
import java.time.ZoneOffset;
import java.time.format.DateTimeFormatter;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.Locale;
import java.util.Map;
import java.util.Set;

public class Receiver {
    static final long HEARTBEAT = 2000000001L;                               // value: Unix time of sending, in seconds
    static final long TEST_MESSAGE = 2000000002L;                            // value: the test number shown in your account
    static final long SAMPLE_FIRST = 2000000101L, SAMPLE_LAST = 2000000104L; // sample release of the integration test
    static final long RESERVED_FIRST = 2000000000L, RESERVED_LAST = 2000999999L;
    static final long DUPLICATE_WINDOW_MS = 60_000;                          // the same value again is a duplicate
    static final DateTimeFormatter STAMP = DateTimeFormatter.ofPattern("HH:mm:ss.SSS").withZone(ZoneOffset.UTC);

    /** Your logic goes here. Called once per release value; duplicates never reach it. */
    static void onValue(long indicatorId, double value) { }

    public static void main(String[] args) throws Exception {
        if (args.length < 1) {
            System.err.println("usage: Receiver <port> [allowed sender IPv4 ...]");
            System.exit(1);
        }
        int port = Integer.parseInt(args[0]);
        Set<String> allowed = new HashSet<>(Arrays.asList(args).subList(1, args.length));
        Map<String, Long> seen = new HashMap<>();   // "indicator ID:raw value bits" -> time of the first copy

        try (DatagramSocket socket = new DatagramSocket(new InetSocketAddress("0.0.0.0", port))) {
            System.out.println("listening on UDP port " + port);
            byte[] buffer = new byte[64];
            while (true) {
                DatagramPacket packet = new DatagramPacket(buffer, buffer.length);
                socket.receive(packet);
                Instant now = Instant.now();
                String sender = packet.getAddress().getHostAddress();
                if (packet.getLength() != 12 || (!allowed.isEmpty() && !allowed.contains(sender))) {
                    continue;   // not a feed message, or not from an agreed sender
                }
                ByteBuffer data = ByteBuffer.wrap(buffer, 0, 12).order(ByteOrder.LITTLE_ENDIAN);
                long indicatorId = Integer.toUnsignedLong(data.getInt());   // the ID is an unsigned 32-bit integer
                long bits = data.getLong();
                double value = Double.longBitsToDouble(bits);

                String kind;
                if (indicatorId == HEARTBEAT) {
                    double nowSeconds = now.getEpochSecond() + now.getNano() / 1e9;
                    kind = String.format(Locale.ROOT, "heartbeat delay_ms=%.1f", (nowSeconds - value) * 1000);
                } else if (indicatorId == TEST_MESSAGE) {
                    kind = "test";
                } else if (indicatorId >= SAMPLE_FIRST && indicatorId <= SAMPLE_LAST) {
                    kind = "sample";
                } else if (indicatorId >= RESERVED_FIRST && indicatorId <= RESERVED_LAST) {
                    kind = "reserved";
                } else {
                    String key = indicatorId + ":" + bits;
                    Long first = seen.get(key);
                    if (first != null && now.toEpochMilli() - first < DUPLICATE_WINDOW_MS) {
                        kind = "duplicate";
                    } else {
                        seen.put(key, now.toEpochMilli());
                        kind = "value";
                        onValue(indicatorId, value);
                    }
                }
                System.out.println(STAMP.format(now) + " " + sender + " " + kind + " id=" + indicatorId + " value=" + value);
            }
        }
    }
}
