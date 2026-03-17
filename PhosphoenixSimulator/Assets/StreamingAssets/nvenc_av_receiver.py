import av
import socket
import struct
import time
from collections import defaultdict, deque
import cv2

HEADER_FMT = "!IHH"
HEADER_SIZE = struct.calcsize(HEADER_FMT)

def main():
    PORT = 5000
    CHUNK_TIMEOUT_S = 0.25

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 16 * 1024 * 1024)
    sock.bind(("0.0.0.0", PORT))
    sock.settimeout(1.0)

    # Decoder context
    codec = av.CodecContext.create("h264", "r")

    # Reassembly: msg_id -> {idx:bytes}, plus last_seen timestamp
    chunks = defaultdict(dict)
    last_seen = {}
    byte_buffer = bytearray()

    frames = 0
    t0 = time.perf_counter()
    last_report = t0

    print(f"Listening on UDP :{PORT}")
    framedata = bytearray()
    try:
        time_data_start = time.perf_counter()
        while True:
            try:
                data, _ = sock.recvfrom(65535)
            except socket.timeout:
                # periodically purge stale partial messages
                now = time.perf_counter()
                purge_stale(chunks, last_seen, now, CHUNK_TIMEOUT_S)
                continue

            now = time.perf_counter()

            msg_id, idx, total = struct.unpack(HEADER_FMT, data[:HEADER_SIZE])
            payload = data[HEADER_SIZE:]

            if payload == b"DELIM_CHUNK":

                time_data_end = time.perf_counter()
                print(f"Received full frame {msg_id} in {(time_data_end - time_data_start)*1000:.1f} ms")

                
                # Critical: PARSE bytestream into decode packets

                for pkt in codec.parse(bytes(byte_buffer)):
                    time_decode_start = time.perf_counter()
                    for frame in codec.decode(pkt):
                        time_decode_end = time.perf_counter()
                        frames += 1
                        # Optional: display or process the decoded frame
                        # For example, convert to numpy and show with OpenCV:
                        print(f"Decoding time of frame {(time_decode_end - time_decode_start)*1000:.1f} ms")
                        img = frame.to_ndarray(format="bgr24")
                        cv2.imshow("Received", img)
                        if cv2.waitKey(1) & 0xFF == ord('q'):
                            return

                # After parsing, clear buffer (simple approach)
                byte_buffer.clear()
                time_data_start = time.perf_counter()
            else:
                byte_buffer.extend(payload)

    except KeyboardInterrupt:
        pass
    finally:
        sock.close()

def purge_stale(chunks, last_seen, now, timeout_s):
    stale = [k for k, t in last_seen.items() if now - t > timeout_s]
    for k in stale:
        chunks.pop(k, None)
        last_seen.pop(k, None)

if __name__ == "__main__":
    main()
