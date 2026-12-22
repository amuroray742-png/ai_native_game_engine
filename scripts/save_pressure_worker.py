"""One finite load generator owned by verify_save_pressure.py."""
import ctypes
import json
import sys
import time


def pulse(mode, start, width, period, count, limit):
    source = bytes(2 * 1024 * 1024) if mode == "copy" else b""
    target = bytearray(len(source))
    result = []
    for i in range(count):
        due = start + period * i
        if int(input()) != due:
            raise RuntimeError("Unexpected burst signal")
        begin = time.monotonic_ns()
        cpu = time.process_time_ns()
        copies = 0
        if mode == "copy":
            while time.monotonic_ns() < due + width:
                target[:] = source
                copies += 1
                if copies == limit:
                    break
        else:
            while time.monotonic_ns() < due + width:
                pass
        result.append([begin, time.monotonic_ns(), time.process_time_ns() - cpu, copies])
    return result


if __name__ == "__main__":
    lib = ctypes.CDLL(None)
    # Only this single-threaded child changes QoS. QOS_CLASS_UTILITY in sys/qos.h.
    if sys.argv[2] == "utility" and lib.pthread_set_qos_class_self_np(0x11, 0) != 0:
        raise RuntimeError("Cannot set worker QoS")
    qos = lib.qos_class_self()
    trace = pulse(sys.argv[1], int(input()), *map(int, sys.argv[3:]))
    if lib.qos_class_self() != qos:
        raise RuntimeError("Worker QoS changed")
    print(json.dumps(dict(qos=qos, trace=trace)))
