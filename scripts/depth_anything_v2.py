#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Local depth model runner for PromptFlow Studio (35th pass).

Runs a monocular depth ONNX model (default target: Depth Anything V2 Small, Apache-2.0)
over a batch of RGB PNG files and writes 8-bit grayscale depth PNGs (white = near).
No network access, no paid API. Dependencies (in a dedicated venv): numpy, pillow, onnxruntime
(onnxruntime-gpu for CUDA).

Contract with LocalDepthModelGenerator (C#):
  --manifest  UTF-8 TSV, one "input.png<TAB>output.png" per line (inputs are already decoded by ffmpeg)
  --model     path to the .onnx file
  --device    auto | cuda | cpu
  --width     output width in px (height follows the input aspect ratio, even)
  --fp16      request FP16 (used only when the model input tensor is float16)
  --wait-inputs  (36th pass) the manifest lists every job up front and the caller is still writing the inputs
              while the model loads: before each job wait for "<input>.ready" (process it) or "<input>.skip"
              (skip it); --wait-timeout seconds per input (default 120), a timeout counts as a skip
Exit codes: 0 = model loaded and every listed image was attempted (per-image failures are
reported on stdout and simply leave no output file), 2 = dependency or model load failure,
3 = bad arguments. The caller validates every output file and falls back to the heuristic
generator for anything missing.

License note: Depth Anything V2 Small is Apache-2.0. The Base/Large/Giant checkpoints are
CC-BY-NC-4.0 (non-commercial) - check before using them for delivered work.
"""
import argparse
import os
import sys
import time

T_START = time.perf_counter()
RUNNER_VERSION = "1"
PATCH = 14
DEFAULT_SIDE = 518
MEAN = (0.485, 0.456, 0.406)
STD = (0.229, 0.224, 0.225)


def log(msg):
    sys.stdout.write(msg + "\n")
    sys.stdout.flush()


def parse_args(argv):
    ap = argparse.ArgumentParser(description="Depth Anything V2 ONNX batch runner")
    ap.add_argument("--manifest")
    ap.add_argument("--input")
    ap.add_argument("--output")
    ap.add_argument("--model", required=True)
    ap.add_argument("--device", default="auto", choices=["auto", "cuda", "cpu"])
    ap.add_argument("--width", type=int, default=512)
    ap.add_argument("--fp16", action="store_true")
    ap.add_argument("--side", type=int, default=DEFAULT_SIDE, help="short side fed to the model (multiple of 14)")
    ap.add_argument("--wait-inputs", action="store_true",
                    help="inputs are still being written: wait for '<input>.ready' (or '<input>.skip') before each job")
    ap.add_argument("--wait-timeout", type=float, default=120.0, help="seconds to wait for one input marker")
    return ap.parse_args(argv)


def wait_input(src, timeout):
    """36th pass: the caller prepares inputs while the model loads. True = ready, False = skipped or timed out."""
    deadline = time.monotonic() + max(0.0, timeout)
    ready, skip = src + ".ready", src + ".skip"
    while True:
        if os.path.exists(ready):
            return True
        if os.path.exists(skip) or time.monotonic() >= deadline:
            return False
        time.sleep(0.01)


def read_jobs(args):
    jobs = []
    if args.manifest:
        with open(args.manifest, "r", encoding="utf-8-sig") as f:
            for line in f:
                line = line.rstrip("\r\n")
                if not line:
                    continue
                parts = line.split("\t")
                if len(parts) != 2:
                    raise ValueError("manifest line needs exactly two tab-separated paths")
                jobs.append((parts[0], parts[1]))
    elif args.input and args.output:
        jobs.append((args.input, args.output))
    return jobs


def pick_providers(ort, device):
    available = ort.get_available_providers()
    if device != "cpu" and "CUDAExecutionProvider" in available:
        # onnxruntime-gpu >= 1.21 ships CUDA/cuDNN as pip wheels (nvidia-*) that are NOT on the DLL search path.
        # Without this call the CUDA provider fails to load (cublasLt64_*.dll missing) and the session silently runs on CPU.
        preload = getattr(ort, "preload_dlls", None)
        if preload is not None:
            try:
                preload()
            except Exception as ex:  # a failed preload only means the CPU fallback below is used
                log("PFS_DEPTH WARN preload_dlls failed: %s" % (ex,))
        return ["CUDAExecutionProvider", "CPUExecutionProvider"]
    if device == "cuda":
        raise RuntimeError("CUDAExecutionProvider not available (install onnxruntime-gpu)")
    return ["CPUExecutionProvider"]


def model_hw(shape, src_w, src_h, side):
    """Model input (h, w): the static shape if the export fixed it, else short side = `side`, both multiples of 14."""
    if len(shape) == 4 and isinstance(shape[2], int) and isinstance(shape[3], int) and shape[2] > 0 and shape[3] > 0:
        return shape[2], shape[3]
    scale = side / float(min(src_w, src_h))
    w = max(PATCH, int(round(src_w * scale / PATCH)) * PATCH)
    h = max(PATCH, int(round(src_h * scale / PATCH)) * PATCH)
    limit = side * 3  # keep extreme panoramas inside 8 GB VRAM
    if max(w, h) > limit:
        k = limit / float(max(w, h))
        w = max(PATCH, int(w * k / PATCH) * PATCH)
        h = max(PATCH, int(h * k / PATCH) * PATCH)
    return h, w


def normalize_depth(np, d):
    """Relative inverse depth (larger = nearer) -> uint8, white = near. Robust 1..99 percentile stretch."""
    d = np.asarray(d, dtype=np.float32)
    d = np.squeeze(d)
    if d.ndim != 2:
        raise ValueError("model output is not a 2-D map: shape %s" % (d.shape,))
    if not np.isfinite(d).all():
        d = np.nan_to_num(d, nan=0.0, posinf=0.0, neginf=0.0)
    lo, hi = np.percentile(d, 1.0), np.percentile(d, 99.0)
    if hi - lo < 1e-6:
        return np.zeros(d.shape, dtype=np.uint8)
    return (np.clip((d - lo) / (hi - lo), 0.0, 1.0) * 255.0 + 0.5).astype(np.uint8)


def main(argv):
    try:
        args = parse_args(argv)
        jobs = read_jobs(args)
    except (SystemExit, ValueError, OSError) as ex:
        if isinstance(ex, SystemExit) and ex.code == 0:
            return 0
        log("PFS_DEPTH ERROR bad arguments: %s" % (ex,))
        return 3
    if not jobs or args.width < 16 or args.side < PATCH:
        log("PFS_DEPTH ERROR nothing to do (need --manifest or --input/--output)")
        return 3
    if not os.path.isfile(args.model):
        log("PFS_DEPTH ERROR model file not found")
        return 2
    try:
        import numpy as np
        import onnxruntime as ort
        from PIL import Image
    except ImportError as ex:
        log("PFS_DEPTH ERROR missing dependency: %s" % (ex,))
        return 2
    t_import = time.perf_counter()
    try:
        providers = pick_providers(ort, args.device)
        so = ort.SessionOptions()
        so.log_severity_level = 3
        sess = ort.InferenceSession(args.model, sess_options=so, providers=providers)
        inp = sess.get_inputs()[0]
        half = "float16" in inp.type
        dtype = np.float16 if half else np.float32
        log("PFS_DEPTH RUNNER v%s provider=%s input=%s fp16=%s requested_fp16=%s"
            % (RUNNER_VERSION, sess.get_providers()[0], inp.type, half, args.fp16))
    except Exception as ex:  # model load failures come in many types (onnxruntime raises its own)
        log("PFS_DEPTH ERROR model load failed: %s" % (ex,))
        return 2

    mean = np.array(MEAN, dtype=np.float32).reshape(1, 1, 3)
    std = np.array(STD, dtype=np.float32).reshape(1, 1, 3)
    side = max(PATCH, (args.side // PATCH) * PATCH)
    bicubic = Image.Resampling.BICUBIC  # Pillow >= 9.1
    ok = 0
    t_session = time.perf_counter()
    waited = first = rest = 0.0  # 37th pass: stage timings, so a slow run can be attributed (wait = caller-side input prep)
    ran = 0
    for src, dst in jobs:
        t_job = time.perf_counter()
        if args.wait_inputs:
            ready = wait_input(src, args.wait_timeout)
            waited += time.perf_counter() - t_job
            t_job = time.perf_counter()
            if not ready:
                log("PFS_DEPTH SKIP\t%s" % (src,))
                continue
        try:
            with Image.open(src) as im:
                rgb = im.convert("RGB")
            w0, h0 = rgb.size
            mh, mw = model_hw(inp.shape, w0, h0, side)
            x = np.asarray(rgb.resize((mw, mh), bicubic), dtype=np.float32) / 255.0
            x = ((x - mean) / std).transpose(2, 0, 1)[None].astype(dtype)
            out = sess.run(None, {inp.name: x})[0]
            depth = normalize_depth(np, out)
            ow = max(16, args.width & ~1)
            oh = max(16, int(round(ow * h0 / float(w0) / 2.0)) * 2)
            Image.fromarray(depth).convert("L").resize((ow, oh), bicubic).save(dst, format="PNG")
            ok += 1
            log("PFS_DEPTH OK\t%s" % (dst,))
        except Exception as ex:  # one bad image must not stop the batch
            try:
                if os.path.exists(dst):
                    os.remove(dst)
            except OSError:
                pass
            log("PFS_DEPTH FAIL\t%s\t%s" % (src, ex))
        if ran == 0:
            first = time.perf_counter() - t_job
        else:
            rest += time.perf_counter() - t_job
        ran += 1
    log("PFS_DEPTH DONE ok=%d total=%d" % (ok, len(jobs)))
    log("PFS_DEPTH TIMING import=%.2f session=%.2f wait=%.2f first=%.2f rest=%.2f total=%.2f jobs=%d"
        % (t_import - T_START, t_session - t_import, waited, first, rest, time.perf_counter() - T_START, ran))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
