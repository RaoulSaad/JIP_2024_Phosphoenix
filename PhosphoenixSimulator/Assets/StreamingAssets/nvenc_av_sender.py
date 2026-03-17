import av
import numpy as np
import socket
import struct
import time

HEADER_FMT = "!IHH"  # msg_id (uint32), chunk_idx (uint16), total_chunks (uint16)
HEADER_SIZE = struct.calcsize(HEADER_FMT)

def main():
    HOST = "127.0.0.1"
    PORT = 5000
    W, H, FPS = 3840, 2160, 60
    W, H = 1920, 1080  # for testing
    BITRATE = 100_000_000  # 50 Mbps
    CHUNK = 1200  # safe-ish UDP payload (fits under MTU with headers)

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 4 * 1024 * 1024)

    # Encode elementary H.264 (Annex B) using NVENC via PyAV
    container = av.open("pipe:", "w", format="h264")
    stream = container.add_stream("h264_nvenc")
    stream.width = W
    stream.height = H
    stream.pix_fmt = "yuv420p"
    stream.bit_rate = BITRATE

    # Important: repeat headers so decoder can recover / join mid-stream better
    stream.options = {
        "preset": "p1",
        "tune": "ll",
        "rc": "cbr",
        "bf": "0",
        "g": str(FPS),           # 1s GOP
        "repeat-headers": "1",   # SPS/PPS more often (helps robustness)
        "zerolatency": "1",
    }

    msg_id = 0
    t0 = time.perf_counter()
    bytes_sent = 0

    try:
        for frame_num in range(600):
            # Craft synthetic frame
            x = np.linspace(0, 1, W, dtype=np.float32)
            y = np.linspace(0, 1, H, dtype=np.float32)
            xx, yy = np.meshgrid(x, y)
            pattern = np.sin(2 * np.pi * (xx + frame_num * 0.01)) * 0.5 + 0.5
            frame_np = np.stack([pattern, pattern * 0.5, pattern * 0.3], axis=-1)
            frame_np = (frame_np * 255).astype(np.uint8)

            # Create AV Frame
            frame = av.VideoFrame.from_ndarray(frame_np, format="rgb24")

            time_start_encode = time.perf_counter()
            for pkt in stream.encode(frame):
                payload = bytes(pkt)
                total = (len(payload) + CHUNK - 1) // CHUNK

                transfer_start = time.perf_counter()
                # Send in chunks
                for i in range(total):
                    part = payload[i * CHUNK : (i + 1) * CHUNK]
                    header = struct.pack(HEADER_FMT, msg_id, i, total)
                    sock.sendto(header + part, (HOST, PORT))
                    bytes_sent += len(part)
                transfer_end = time.perf_counter()
                print(f"Frame {frame_num} sent in {(transfer_end - transfer_start)*1000:.1f} ms")
                # Send delimiter packet (b"DELIM_CHUNK")
                delim_header = struct.pack(HEADER_FMT, msg_id, 0xFFFF, 0)
                sock.sendto(delim_header + b"DELIM_CHUNK", (HOST, PORT))
                bytes_sent += len(b"DELIM_CHUNK")

                msg_id = (msg_id + 1) & 0xFFFFFFFF
            time_end_encode = time.perf_counter()
            print(f"Encode + Transfer time: {(time_end_encode - time_start_encode)*1000:.1f} ms")

        # flush
        for pkt in stream.encode():
            _ = bytes(pkt)

    finally:
        container.close()
        sock.close()

if __name__ == "__main__":
    main()
