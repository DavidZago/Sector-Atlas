"""Time Sector Atlas's published Windows disk reader. Usage: python tests/measure_queue_depth.py"""

import argparse
import ctypes as c
import statistics
import time
from pathlib import Path


MIB = 1024 * 1024
DEPTH_ORDERS = ((8, 16, 32), (16, 32, 8), (32, 8, 16),
                (32, 16, 8), (16, 8, 32), (8, 32, 16))
DiskFound = c.CFUNCTYPE(None, c.c_wchar_p, c.c_wchar_p, c.c_int, c.c_int64,
                       c.c_uint32, c.c_uint32, c.c_int64)
Cancelled = c.CFUNCTYPE(c.c_int)
Report = c.CFUNCTYPE(c.c_int, c.c_int64, c.c_int64, c.c_uint32)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--disk", type=int, default=0)
    parser.add_argument("--operation", choices=("verify", "read"), default="verify")
    parser.add_argument("--pair", type=int, nargs=2, metavar=("A", "B"),
                        help="Compare two queue depths from 1 to 32 in six alternating rounds.")
    args = parser.parse_args()
    orders = DEPTH_ORDERS
    if args.pair is not None:
        a, b = args.pair
        if a == b or not (1 <= a <= 32 and 1 <= b <= 32):
            parser.error("--pair requires two distinct queue depths between 1 and 32")
        orders = ((a, b), (b, a)) * 3
    pointer = Path(__file__).resolve().parents[1] / "build" / "current-build.txt"
    dll = Path(pointer.read_text(encoding="utf-8-sig").strip()).with_name("SectorIO.dll")
    native = c.CDLL(str(dll))
    disks = {}

    @DiskFound
    def found(path, name, number, length, sector_bytes, error, media_count):
        disks[number] = (path, name, length, sector_bytes, error, media_count)

    native.DmEnumerateDisks.argtypes = [DiskFound]
    native.DmEnumerateDisks.restype = c.c_uint32
    status = native.DmEnumerateDisks(found)
    if status or args.disk not in disks:
        raise SystemExit(f"Cannot enumerate disk {args.disk} (Win32 {status})")
    path, name, length, sector_bytes, error, media_count = disks[args.disk]
    if error or not sector_bytes or length < 1280 * MIB or MIB % sector_bytes:
        raise SystemExit(f"Unsupported geometry: {length} bytes, {sector_bytes} B/sector, Win32 {error}")
    run = native.DmVerifyRangeWithDepth if args.operation == "verify" else native.DmProbeRangeWithDepth
    run.argtypes = [c.c_wchar_p, c.c_int, c.c_int64, c.c_uint32, c.c_int64, c.c_int64,
                    c.c_int64, c.c_uint32, Cancelled, Report, c.POINTER(c.c_int)]
    run.restype = c.c_uint32
    first = 1024 * MIB // sector_bytes
    count = 256 * MIB // sector_bytes
    cancelled = Cancelled(lambda: 0)
    print(f"{dll}\n{name} | disk {args.disk} | {length} bytes | {sector_bytes} B/sector")
    print(f"{args.operation}: 256 MiB, LBA {first} through {first + count - 1}", flush=True)

    def timed(depth, sectors):
        ranges = []

        @Report
        def complete(lba, completed, status):
            ranges.append((lba, completed, status))
            return int(status == 0)

        attempted = c.c_int()
        start = time.perf_counter()
        status = run(path, args.disk, length, sector_bytes, first, sectors, media_count,
                     depth, cancelled, complete, c.byref(attempted))
        seconds = time.perf_counter() - start
        position = first
        for lba, completed, range_status in sorted(ranges):
            if range_status or lba != position or completed <= 0 or completed > first + sectors - position:
                raise SystemExit(f"Depth {depth}: incomplete coverage at {position}, "
                                 f"range ({lba}, {completed}), Win32 {range_status}")
            position += completed
        if status or attempted.value != 1 or position != first + sectors:
            raise SystemExit(f"Depth {depth}: Win32 {status}, attempted {attempted.value}, "
                             f"{position - first}/{sectors} sectors")
        return seconds

    for depth in orders[0]:
        timed(depth, 32 * MIB // sector_bytes)
    times = {depth: [] for depth in orders[0]}
    for round_number, order in enumerate(orders, 1):
        for depth in order:
            seconds = timed(depth, count)
            times[depth].append(seconds)
            print(f"Round {round_number}, depth {depth}: {seconds * 1000:.3f} ms", flush=True)
    for depth, seconds in times.items():
        median = statistics.median(seconds)
        print(f"Depth {depth}: median {median * 1000:.2f} ms "
              f"(range {min(seconds) * 1000:.2f}..{max(seconds) * 1000:.2f}), "
              f"{256 / median:.1f} MiB covered per second")


if __name__ == "__main__":
    main()
