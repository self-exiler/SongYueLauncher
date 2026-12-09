import os
import re
import shutil
import subprocess
import sys
import sysconfig
from importlib import metadata
from pathlib import Path


def check_sdk(arch, legacy):
    versions = {}
    for dist in metadata.distributions():
        name = re.sub(r"[-_.]+", "-", dist.metadata.get("Name", "")).lower()
        if name == "rocm" or name.startswith("rocm-sdk-"):
            if name in versions:
                raise RuntimeError(f"Duplicate ROCm distribution: {name}")
            versions[name] = dist.version

    baseline = versions.get("rocm")
    if not baseline:
        raise RuntimeError("Missing ROCm metapackage")

    required = {"rocm-sdk-core", "rocm-sdk-libraries", "rocm-sdk-devel"}
    required.update(name for name in versions if name.startswith("rocm-sdk-device-"))
    if not legacy:
        required.add(f"rocm-sdk-device-{arch}")
    for name in sorted(required):
        found = versions.get(name)
        if found != baseline:
            raise RuntimeError(f"{name}: expected {baseline}, found {found or 'missing'}")
    print(f"ROCm SDK: {baseline}")

    scripts = Path(sys.executable).parent
    sdk = scripts / "rocm-sdk.exe"
    subprocess.run([str(sdk), "init"], check=True, timeout=180)
    root = subprocess.check_output([str(sdk), "path", "--root"], text=True, timeout=30).strip()
    if not Path(root).is_absolute() or not Path(root).is_dir():
        raise RuntimeError(f"Invalid ROCm SDK root: {root!r}")
    os.environ["HIP_PATH"] = os.environ["ROCM_PATH"] = root

    # Some Windows builds moved rocm_kpack.dll to core. Only copy from the SDK
    # in this candidate, after both distributions passed the version check.
    site = Path(sysconfig.get_path("purelib"))
    source = site / "_rocm_sdk_core" / "bin" / "rocm_kpack.dll"
    target = site / "_rocm_sdk_devel" / "bin" / source.name
    if source.is_file() and target.parent.is_dir() and not target.exists():
        shutil.copy2(source, target)
        print("Copied matching rocm_kpack.dll from the ROCm core package")

    subprocess.run([str(scripts / "hipcc.exe"), "--version"], check=True, timeout=60)


def list_devices(torch):
    if not torch.version.hip or not torch.cuda.is_available():
        raise RuntimeError("PyTorch has no visible ROCm GPU")

    print(f"PyTorch {torch.__version__} / HIP {torch.version.hip}")
    devices = []
    for index in range(torch.cuda.device_count()):
        properties = torch.cuda.get_device_properties(index)
        arch = (getattr(properties, "gcnArchName", "") or "").split(":", 1)[0].lower()
        print(f"[{index}] {properties.name} ({arch or 'unknown arch'})")
        devices.append((index, arch))
    return devices


def run_gpu_checks(torch, devices, expected_arch):
    from torchvision.ops import nms

    index = next((i for i, arch in devices if arch == expected_arch), None)
    if index is None:
        raise RuntimeError(f"No visible ROCm GPU with architecture {expected_arch}")

    device = torch.device("cuda", index)
    matrix = torch.tensor([[1.0, 2.0], [3.0, 4.0]], device=device)
    if (matrix @ matrix).cpu().tolist() != [[7.0, 10.0], [15.0, 22.0]]:
        raise RuntimeError("Unexpected PyTorch GPU matrix multiplication result")

    boxes = torch.tensor([[0.0, 0.0, 2.0, 2.0], [0.0, 0.0, 2.0, 2.0]], device=device)
    scores = torch.tensor([0.9, 0.5], device=device)
    if nms(boxes, scores, 0.5).cpu().tolist() != [0]:
        raise RuntimeError("Unexpected torchvision GPU NMS result")
    print(f"GPU [{index}] {expected_arch}: PyTorch matmul and torchvision NMS passed")


def main():
    verify = len(sys.argv) > 1
    if verify:
        check_sdk(sys.argv[1], legacy=sys.argv[2] == "legacy")

    import torch

    devices = list_devices(torch)
    if verify:
        run_gpu_checks(torch, devices, sys.argv[1])


if __name__ == "__main__":
    main()
