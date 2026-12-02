import argparse
import hashlib
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from urllib.request import urlopen
from xml.etree import ElementTree

import numpy as np
from scipy.spatial import cKDTree


PILOT_DIRECTORY = Path(__file__).resolve().parent
PROJECT_ROOT = PILOT_DIRECTORY.parents[1]
ROOT = PROJECT_ROOT / "artifacts" / "scene-training"
SOURCE = "https://hkust-vgd.ust.hk/scenenn/"
TRAIN = "005 015 025 045 052 066 074 082 206 311 337 526".split()
VALIDATION = "021 038 202 308 524 622".split()
TEST = "014 032 073 201 522 621".split()
TYPES = {
    "float": "<f4", "double": "<f8", "int": "<i4", "uint": "<u4",
    "uchar": "u1", "ushort": "<u2", "short": "<i2", "char": "i1",
}


def read_vertices(stream, maximum_rows=None):
    if stream.readline().strip() != b"ply":
        raise ValueError("Expected a PLY file")
    count = None
    columns = []
    element = None
    for _ in range(100):
        fields = stream.readline(512).decode("ascii").split()
        if not fields:
            raise ValueError("Incomplete PLY header")
        if fields[0] == "format" and fields[1] != "binary_little_endian":
            raise ValueError("Expected binary little-endian PLY")
        if fields[0] == "element":
            element = fields[1]
            if element == "vertex":
                count = int(fields[2])
        if fields[0] == "property" and element == "vertex":
            columns.append((fields[2], TYPES[fields[1]]))
        if fields[0] == "end_header":
            break
    else:
        raise ValueError("PLY header too long")
    dtype = np.dtype(columns)
    if count is None or not 0 < count <= 8_000_000 or count * dtype.itemsize > 210_000_000:
        raise ValueError("Unexpected PLY vertex count")
    requested = min(count, maximum_rows) if maximum_rows is not None else count
    return np.frombuffer(stream.read(requested * dtype.itemsize), count=requested, dtype=dtype)


def xyz(vertices):
    return np.column_stack([vertices[axis] for axis in ("x", "y", "z")])


def rgb(vertices):
    return np.column_stack([vertices[channel] for channel in ("red", "green", "blue")])


def ensure_annotation(relative, destination, checksums):
    expected = checksums[relative]
    if destination.is_file() and hashlib.md5(destination.read_bytes()).hexdigest() == expected:
        return
    with urlopen(SOURCE + relative, timeout=35) as stream:
        content = stream.read(6_000_000)
    if hashlib.md5(content).hexdigest() != expected:
        raise ValueError(f"Publisher checksum mismatch: {relative}")
    destination.write_bytes(content)


def prepare(scan, checksums):
    destination = ROOT / "prepared" / f"{scan}.npz"
    if destination.is_file():
        return f"{scan}: cached"
    mesh = ROOT / "scenenn" / f"{scan}-1.ply"
    annotation = ROOT / "scenenn" / f"{scan}.xml"
    ensure_annotation(f"downsample/{scan}/{scan}-1.ply", mesh, checksums)
    ensure_annotation(f"main/{scan}/{scan}.xml", annotation, checksums)
    with mesh.open("rb") as stream:
        labeled = read_vertices(stream)
    id_to_text = {int(node.get("id")): node.get("text") or "" for node in ElementTree.parse(annotation).findall("label")}
    text = np.array([id_to_text.get(int(label), "") for label in labeled["label"]])
    points = xyz(labeled)
    # The downsampled releases contain the annotation colors. Recover RGB from the separate color mesh.
    path = f"contrib/color_ply/{scan}_color.ply"
    with urlopen(SOURCE + path, timeout=35) as stream:
        color_mesh = read_vertices(stream)
    color_points = xyz(color_mesh)
    distance, nearest = cKDTree(color_points).query(points, k=1)
    reliable = distance < 0.055
    if reliable.mean() < 0.92:
        # The same vertices can be exported in the pre-alignment coordinate frame.
        with urlopen(SOURCE + f"main/{scan}/{scan}.ply", timeout=35) as stream:
            aligned_sample = xyz(read_vertices(stream, 16_384))
        original_sample = color_points[:len(aligned_sample)]
        aligned_center = aligned_sample.mean(0)
        original_center = original_sample.mean(0)
        u, _, vt = np.linalg.svd((original_sample - original_center).T @ (aligned_sample - aligned_center))
        u[:, -1] *= np.sign(np.linalg.det(u @ vt))
        rotation = u @ vt
        recovered = (original_sample - original_center) @ rotation + aligned_center
        if np.linalg.norm(recovered - aligned_sample, axis=1).mean() < 0.015:
            color_points = (color_points - original_center) @ rotation + aligned_center
            distance, nearest = cKDTree(color_points).query(points, k=1)
            reliable = distance < 0.055
    if reliable.mean() < 0.92:
        raise ValueError(f"{scan} color mesh coverage only {reliable.mean():.1%}")
    colors = rgb(color_mesh[nearest[reliable]])
    if np.all(colors == rgb(labeled[reliable]), axis=1).mean() > 0.35:
        raise ValueError(f"{scan}: RGB agrees with label colors")
    # SceneNN meshes use Y up. Scaniverse and PTv3 expect Z up.
    coords = points[reliable][:, [0, 2, 1]].copy()
    coords[:, 1] *= -1
    np.savez_compressed(destination, xyz=coords, rgb=colors, names=text[reliable])
    return f"{scan}: {len(coords)} points, median RGB match {np.median(distance[reliable]):.3f} m"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("scans", nargs="*", default=TRAIN + VALIDATION + TEST)
    args = parser.parse_args()
    (ROOT / "prepared").mkdir(parents=True, exist_ok=True)
    (ROOT / "scenenn").mkdir(exist_ok=True)
    with urlopen(SOURCE + "check.txt", timeout=20) as stream:
        checksums = {path.removeprefix("./"): digest for digest, path in
                     (line.split(maxsplit=1) for line in stream.read(300_000).decode("ascii").splitlines() if line)}

    def job(scan):
        try:
            return prepare(scan, checksums)
        except (OSError, ValueError, KeyError) as error:
            return f"{scan}: {error}"

    with ThreadPoolExecutor(max_workers=6) as workers:
        for result in workers.map(job, args.scans):
            print(result, flush=True)


if __name__ == "__main__":
    main()
