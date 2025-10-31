import sys
import time
import cv2
import numpy as np
import socket
import struct
import os
import threading
import tkinter as tk
from tkinter import ttk
import importlib
import inspect
import json
import mmap, struct, tempfile
import math


from collections import deque

from dynaphos.image_processing import sobel_processor, canny_processor
from dynaphos.simulator import GaussianSimulator
from dynaphos.utils import load_params, load_coordinates_from_yaml, Map
from dynaphos.cortex_models import get_visual_field_coordinates_from_cortex_full

from base_processing_algorithm import BaseProcessingAlgorithm

MEASURE_TIMES = False # Set to True to measure the times of receiving, processing and sending images
N_TIME_MEASUREMENTS = 1000
elapsed_times_r1 = []
elapsed_times_proc = []
elapsed_times_s2 = []

# Paths for storing the files (hard-coded, please change them to match your desired directory)
file_path_r1 = 'C:/Users/XR Zone/Documents/measurements_r1.json'
file_path_proc = 'C:/Users/XR Zone/Documents/measurements_proc.json'
file_path_s2 = 'C:/Users/XR Zone/Documents/measurements_s2.json'


def write_measurements_to_json(file_path, elapsed_times):
    stringified_times_ms = [str(round(t * 1000)) for t in elapsed_times]
    data = {"measurements": stringified_times_ms}
    with open(file_path, 'w') as json_file:
        json.dump(data, json_file)
    print("File stored at " + file_path + " is complete")

print("Python is running!")

# 64-byte header layout (little-endian)
MAGIC = 0x50484F53  # "PHOS"
HEADER_SIZE  = 64
OFF_MAGIC    = 0
OFF_W        = 4
OFF_H        = 6
OFF_C        = 8
OFF_ACTIVE   = 10   # uint16, 0 or 1
OFF_COUNTER  = 12   # uint64
OFF_DATASIZE = 20   # uint64 (bytes per buffer)
OFF_GAZE0_X, OFF_GAZE0_Y = 28, 32   # gaze for buffer 0 (float32, float32)
OFF_GAZE1_X, OFF_GAZE1_Y = 36, 40   # gaze for buffer 1
OFF_FLAG = 50   # Quit flag

IN_QUEUE_MAX = 8  # tweak as you like

# Get the shutdown file path from the command-line argument
if len(sys.argv) == 5:
    shutdown_file = sys.argv[1].strip('"')
    python_dir = sys.argv[2].strip('"')

    # resolution of phosphenes that are sent back to Unity
    cropWidthPixels = int(sys.argv[3])
    cropHeightPixels = int(sys.argv[4])

else:
    print("Incorrect program arguments! We need 4 of them.", flush=True)
    sys.exit(1)

# Buffers and control variables
buffers = [np.zeros((cropHeightPixels, cropWidthPixels), dtype=np.uint8) for _ in range(2)]
most_recent_image = 0
is_reading_image_buffer = False
image_being_written = 1

def crop_with_black(img, cx, cy, crop_w, crop_h):
    """
    img:  HxW or HxWxC (uint8)
    (cx, cy): center in pixel coords (x right, y down)
    Returns: crop_h x crop_w (or crop_h x crop_w x C) with black padding.
    """
    H, W = img.shape[:2]
    C = 1 if img.ndim == 2 else img.shape[2]

    # output (already black)
    out = np.zeros((crop_h, crop_w, C), dtype=img.dtype) if C > 1 \
          else np.zeros((crop_h, crop_w), dtype=img.dtype)
    # print(f"the gaze: {cx, cy}")
    # bottom-left of desired crop in source
    left = int(math.floor(cx - crop_w / 2))
    bottom  = int(math.floor(cy - crop_h / 2))

    # source rect (clamped to image)
    src_x0 = max(0, left)
    src_y0 = max(0, bottom)

    # destination offsets when crop starts before 0
    dst_x0 = max(0, -left)
    dst_y0 = max(0, -bottom)

    # copy width/height limited by both src and dst space
    copy_w = max(0, min(crop_w - dst_x0, W - src_x0))
    copy_h = max(0, min(crop_h - dst_y0, H - src_y0))
    if copy_w <= 0 or copy_h <= 0:
        return out  # entirely out of bounds -> black

    # NOTE: NumPy is [y, x] (rows, cols)
    if C == 1:
        out[dst_y0:dst_y0+copy_h, dst_x0:dst_x0+copy_w] = \
            img[src_y0:src_y0+copy_h, src_x0:src_x0+copy_w]
    else:
        out[dst_y0:dst_y0+copy_h, dst_x0:dst_x0+copy_w, :] = \
            img[src_y0:src_y0+copy_h, src_x0:src_x0+copy_w, :]

    return out

# Initialize the GUI application
class FilterApp(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title("Algorithm Selection")

        # Dropdown for selecting filters
        self.filter_var = tk.StringVar(self)
        self.filter_dropdown = ttk.Combobox(self, textvariable=self.filter_var)
        self.filter_dropdown.set("Select Algorithm")  # Set default value
        self.filter_dropdown.pack(pady=10)

        # Button to start the video processing
        self.start_button = ttk.Button(self, text="Start Simulation", command=self.start_processing)
        self.start_button.pack(pady=10)

        # Populate the dropdown with available formatters
        self.algorithms = self.get_algorithms()
        self.filter_dropdown['values'] = list(self.algorithms.keys())

    def get_algorithms(self):
        # Dictionary to hold algorithm classes
        algorithms_dict = {}

        # Loop through all the files in the algorithms/ directory.
        for file in [f for f in os.listdir(python_dir + "/processing_algorithms") if f.endswith(".py") and not f.startswith("__")]:
            module_name = file.split(".")[0]
            if module_name:
                try:
                    # Import that module dynamically.
                    module = importlib.import_module(f"processing_algorithms.{module_name}")
                    # Get all the classes present in the module.
                    classes = inspect.getmembers(module, inspect.isclass)

                    for name, algorithm_class in classes:
                        if issubclass(algorithm_class, BaseProcessingAlgorithm) and name != "BaseProcessingAlgorithm":
                            algorithms_dict[name] = algorithm_class
                except ModuleNotFoundError as e:
                    print(f"Error importing {module_name}: {e}")
        return algorithms_dict

    def start_processing(self):
        # Get the selected filter
        algorithm_name = self.filter_var.get()
        if algorithm_name in self.algorithms:
            algorithm_class = self.algorithms[algorithm_name]
            algorithm = algorithm_class()

            _params = load_params(python_dir + '/params.yaml')
            #_in_video = 0  # use 0 for webcam, or string with video path
            main(_params, algorithm, self)  # Pass selected filter
        else:
            print("Please select a valid filter!")



def main(params: dict, algorithm, FilterApp):
    global data, is_reading_image_buffer
    # Load coordinates and set up simulator
    FilterApp.destroy()
    coordinates_cortex = load_coordinates_from_yaml(python_dir + '/grid_coords_dipole_valid.yaml', n_coordinates=1500)
    coordinates_cortex = Map(*coordinates_cortex)
    coordinates_visual_field = get_visual_field_coordinates_from_cortex_full(params['cortex_model'], coordinates_cortex)
    simulator = GaussianSimulator(params, coordinates_visual_field)
    resolution = params['run']['resolution']
    fps = params['run']['fps']

    #-----------------------#
    #     Shared Memory     #
    #-----------------------#
    
    # Helper function for initializing shared memory (in & out)
    def open_named_mapping(tag, length, access):
        return mmap.mmap(-1, length, tagname=tag, access=access)

    # ==== Initialize memory in (Unity -> Python) ==== #
    def read_header(mm):
        mm.seek(0)
        hdr = mm.read(HEADER_SIZE)
        magic = struct.unpack_from("<I", hdr, OFF_MAGIC)[0]
        tries = 0
        while magic != MAGIC and tries < 100:
            time.sleep(0.005)
            mm.seek(0); hdr = mm.read(HEADER_SIZE)
            magic = struct.unpack_from("<I", hdr, OFF_MAGIC)[0]
            tries += 1
        assert magic == MAGIC, f"Wrong magic number"
        w  = struct.unpack_from("<H", hdr, OFF_W)[0]
        h  = struct.unpack_from("<H", hdr, OFF_H)[0]
        c  = struct.unpack_from("<H", hdr, OFF_C)[0]
        ds = struct.unpack_from("<Q", hdr, OFF_DATASIZE)[0]
        return w, h, c, ds
    
    # Get the Initial total size of the shared memory by reading the information from the header
    mm_in = None
    last_err_in = None
    retries = 200
    for _ in range(retries):
        try:
            mm_in = open_named_mapping("Phos_Shared_In", HEADER_SIZE, mmap.ACCESS_READ)
            break
        except OSError as e:
            last_err_in = e
            time.sleep(0.01)
    if mm_in is None:
        raise last_err_in

    _, _, _, in_ds = read_header(mm_in)
    mm_in.close()
    
    # Initialize Memory In with the correct size
    mm_in = open_named_mapping("Phos_Shared_In", HEADER_SIZE + (in_ds * 2), mmap.ACCESS_READ)
    in_w, in_h, in_c, in_ds = read_header(mm_in)
    assert in_c == 3, f"Expected 3-channel RGB from Unity, got {in_c}"
    buf0_off_in = HEADER_SIZE
    buf1_off_in = HEADER_SIZE + in_ds
    #------------------------------------------------------------------------------------------------#
    
    # ==== Thread for reading frames from shared memory ====
    
    # Bounded frame queue (overwrite oldest when full)
    frame_queue = deque(maxlen=IN_QUEUE_MAX)
    q_lock = threading.Lock()
    q_cond = threading.Condition(q_lock)
    stop_event = threading.Event()

    # single memoryview for the whole mapping
    mv_in = memoryview(mm_in)                 
    unpack_from = struct.unpack_from
    
    # Slice the two data buffers (no copy)
    buf0 = mv_in[buf0_off_in : buf0_off_in + in_ds]
    buf1 = mv_in[buf1_off_in : buf1_off_in + in_ds]
    
    # Zero-copy NumPy views onto each buffer
    img0 = np.frombuffer(buf0, dtype=np.uint8).reshape(in_h, in_w, in_c)
    img1 = np.frombuffer(buf1, dtype=np.uint8).reshape(in_h, in_w, in_c)
    
    # If Unity wrote the texture upside-down, make flipped views (still zero-copy)
    view0 = img0[::-1, :, :]   # negative stride view, no allocation
    view1 = img1[::-1, :, :]
    
    # Reusable work buffers if you need to detach from the mmap
    workA = np.empty((in_h, in_w, in_c), dtype=np.uint8)
    workB = np.empty_like(workA)
    
    # Gaze offsets for both buffers
    GAZE0_OFF = OFF_GAZE0_X
    GAZE1_OFF = OFF_GAZE1_X

    def shm_reader_loop():
        last_counter = 0
        useA = True
        while not stop_event.is_set():
            start = time.time()
            # poll the frame counter
            cnt = unpack_from("<Q", mv_in, OFF_COUNTER)[0]
            if cnt == 0 or cnt == last_counter:
                time.sleep(0.001)   # tiny yield
                continue
            last_counter = cnt

            # which buffer is active for THIS counter?
            active = unpack_from("<H", mv_in, OFF_ACTIVE)[0]

            # read gaze belonging to that buffer
            if active == 0:
                gx, gy = unpack_from("<ff", mv_in, GAZE0_OFF)
                src = view0
            else:
                gx, gy = unpack_from("<ff", mv_in, GAZE1_OFF)
                src = view1

            # detach from mmap by copying into a reusable work buffer
            dst = workA if useA else workB
            useA = not useA
            np.copyto(dst, src, casting="no")   # single memcpy

            # enqueue the ready frame (dst is stable; no aliasing with mmap)
            with q_cond:
                frame_queue.append((dst, gx, gy))
                q_cond.notify()

    # start the reader
    reader_thread = threading.Thread(target=shm_reader_loop, daemon=True)
    reader_thread.start()

    #------------------------------------------------------------------------------------------------#
    
    # ==== Initialize memory out (Python -> Unity) ==== #

    out_w, out_h, out_c = cropWidthPixels, cropHeightPixels, 1
    out_ds = out_w * out_h * out_c
    total_out = HEADER_SIZE + out_ds * 2
    
    mm_out = open_named_mapping("Phos_Shared_Out", total_out, mmap.ACCESS_WRITE)
    
    # write output header once
    hdr = bytearray(HEADER_SIZE)
    struct.pack_into("<I", hdr, OFF_MAGIC, MAGIC)
    struct.pack_into("<H", hdr, OFF_W, out_w)
    struct.pack_into("<H", hdr, OFF_H, out_h)
    struct.pack_into("<H", hdr, OFF_C, out_c)
    struct.pack_into("<H", hdr, OFF_ACTIVE, 0)
    struct.pack_into("<Q", hdr, OFF_COUNTER, 0)
    struct.pack_into("<Q", hdr, OFF_DATASIZE, out_ds)
    mm_out.seek(0); mm_out.write(hdr); mm_out.flush()

    buf0_off_out = HEADER_SIZE
    buf1_off_out = HEADER_SIZE + out_ds

    print(f"Python wrote header in mmap Python -> Unity")


    mv_out = memoryview(mm_out)  # Allocate memory view once
    buf0 = mv_out[buf0_off_out : buf0_off_out + out_ds]
    buf1 = mv_out[buf1_off_out : buf1_off_out + out_ds]

    # Helpers to read and write to shared memory
    unpack_from = struct.unpack_from
    pack_into   = struct.pack_into
    def publish_phosphenes(gray):
        active = unpack_from("<H", mv_out, OFF_ACTIVE)[0]
        dst = buf1 if active == 0 else buf0   # choose inactive buffer
    
        # copy bytes into shared buffer (zero-copy at C level)
        dst[:len(gray)] = gray
    
        # bump frame counter and flip active buffer
        cnt = unpack_from("<Q", mv_out, OFF_COUNTER)[0] + 1
        pack_into("<Q", mv_out, OFF_COUNTER, cnt)
        pack_into("<H", mv_out, OFF_ACTIVE, 1 - active)

    #-----------------#
    #    Main loop    #
    #-----------------#
    prev = 0
    while True:

        # === Check if simulation ended ===
        flags = struct.unpack_from("<H", mv_in, OFF_FLAG)[0]
        if flags:
            break

        # === Read latest Unity frame from shared memory ===
        # start_time = time.time()
        with q_cond:
            if stop_event.is_set():
                break
            
            if not bool(frame_queue):
                q_cond.wait(timeout=0.005)
                continue

            img_in, gx, gy = frame_queue.popleft()
        # end_time = time.time()
        # print(f"Reading a frame in Python: {(end_time - start_time) * 1000} ms")
        
        # TODO: Apply our processing pipeline here and send result to Unity
        
        
        # === Placeholder pipeline for testing: just crop around gaze position and draw phosphenes with edge detection ===

        # start_time = time.time()
        frame_in = crop_with_black(img_in, gx, gy, cropWidthPixels, cropHeightPixels) # Crop frame around gaze
        frame = cv2.resize(frame_in, resolution, cv2.INTER_LINEAR) # match your processing resolution
        stim_pattern = algorithm.process(frame, params, simulator) # Process the frame using the selected algorithm

        # Generate phosphenes
        phosphenes = simulator(stim_pattern)
        phosphenes = phosphenes.cpu().numpy() * 255
        phosphenes = np.round(phosphenes).astype('uint8')

        # Resize output back to crop size
        resizedPhosphenes = cv2.resize(phosphenes, (cropWidthPixels, cropHeightPixels), interpolation=cv2.INTER_LINEAR)
        # end_time = time.time()
        # print(f"Placeholder time: {(end_time - start_time)*1000} ms")
        
        # === End of placeholder ===

        # === Publish phosphenes back to Unity ===
        # start_time = time.time()
        data = np.ascontiguousarray(resizedPhosphenes[::-1]).tobytes() # Flip phosphenes to match Unity textures
        publish_phosphenes(data) # publish to inactive buffer in shared memory
        # end_time = time.time()
        # print(f"Send phosphenes to shared memory: {(end_time - start_time) * 1000} ms")

    stop_event.set()
    with q_cond:
        q_cond.notify_all()
    try:
        reader_thread.join(timeout=1.0)
    except Exception:
        pass

    mm_in.close(); f_in.close()
    mm_out.close(); f_out.close()

    print("Python is done <3")

if __name__ == '__main__':
    app = FilterApp()
    app.mainloop()
    sys.exit()