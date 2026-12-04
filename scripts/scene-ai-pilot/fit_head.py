import argparse
import csv
import hashlib
import importlib.util
import json
import re
from pathlib import Path
from time import perf_counter
from urllib.request import urlopen

import numpy as np
import point_transformer_v3 as ptv3
import torch

from prepare_scenenn import PILOT_DIRECTORY, PROJECT_ROOT, ROOT, TEST, TRAIN, VALIDATION, read_vertices, rgb, xyz


CLASSES = ["other", "wall", "floor", "chair", "table_or_desk", "door", "window", "ceiling", "monitor", "board"]
BASE_CLASSES = np.array([1, 2, 0, 0, 3, 0, 4, 5, 6, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0])
REVIEWED_CLASSES = {"Wall": 1, "Floor": 2, "Chair": 3, "Table": 4, "Desk": 4, "Door": 5,
                    "Window": 6, "Ceiling": 7, "Monitor": 8, "Board": 9}
REVIEWED_HEADER = "capture_id,source_sha256,point_index,x_m,y_m,z_m,r,g,b,label".split(",")
BASE_SHA = "40206376ff2f83f48e4d1bc27d5c5d96be7c87c5d11eb45fe7be501959040e7f"
BASE_URL = (
    "https://huggingface.co/Pointcept/PointTransformerV3/resolve/"
    "5e25cfaf759289b03db1f90f143b3dc5172929d3/"
    "scannet-semseg-pt-v3m1-0-base/model/model_best.pth"
)
PUBLISHED_HEAD = PILOT_DIRECTORY / "scene-head-pilot.npz"

worker_path = PROJECT_ROOT / "SubTerra" / "Assets" / "SceneAi" / "segment.py"
spec = importlib.util.spec_from_file_location("base_scene_worker", worker_path)
worker = importlib.util.module_from_spec(spec)
spec.loader.exec_module(worker)


def target(name):
    label = re.sub(r"[\d\s_-]+$", "", name.lower().strip()).replace("_", " ")
    if not label:
        return -1
    if label in ("chair", "small chair", "seat"):
        return 3
    if label in ("desk", "table", "table top", "study desk", "computer desk", "computer table", "long desk", "desktable"):
        return 4
    if label in ("ceiling", "roof"):
        return 7
    if label in ("monitor", "tv", "television"):
        return 8
    if label in ("whiteboard", "blackboard"):
        return 9
    return CLASSES.index(label) if label in ("wall", "floor", "door", "window") else 0


def backbone(path):
    if not path.is_file():
        path.parent.mkdir(parents=True, exist_ok=True)
        partial = path.with_suffix(".part")
        print("Downloading the pinned PTv3 checkpoint (~555 MB)", flush=True)
        digest = hashlib.sha256()
        received = 0
        with urlopen(BASE_URL, timeout=45) as response, partial.open("wb") as output:
            for chunk in iter(lambda: response.read(1024 * 1024), b""):
                received += len(chunk)
                if received > 600_000_000:
                    raise ValueError("PTv3 checkpoint exceeds the expected size")
                digest.update(chunk)
                output.write(chunk)
        if digest.hexdigest() != BASE_SHA:
            raise ValueError("Downloaded PTv3 checkpoint differs from its pinned SHA-256")
        partial.replace(path)
    else:
        with path.open("rb") as checkpoint:
            if hashlib.file_digest(checkpoint, "sha256").hexdigest() != BASE_SHA:
                raise ValueError(f"PTv3 checkpoint differs from its pinned SHA-256: {path}")
    ptv3.set_backend(attention="sdpa", conv="torch", layer_norm="torch")
    return ptv3.load("ptv3_scannet", weights=path, warmup=False, device="cpu")


def infer_features(model, coords, colors):
    normals = worker.normals_for(coords)
    chunks = list(worker.partitions(coords, np.arange(len(coords))))
    embedding = np.empty((len(coords), 64), np.float32)
    base = np.empty(len(coords), np.int64)
    with torch.inference_mode():
        for core in chunks:
            low = coords[core].min(0) - .4
            high = coords[core].max(0) + .4
            context = np.flatnonzero(((coords >= low) & (coords <= high)).all(1))
            extra = np.setdiff1d(context, core, assume_unique=True)
            if len(extra) > 4000:
                distance = ((coords[extra] - coords[core].mean(0)) ** 2).sum(1)
                extra = extra[np.argsort(distance, kind="stable")[:4000]]
            selected = np.concatenate((core, extra))
            features = model.embed(coords[selected], colors[selected], normals[selected])[:len(core)]
            embedding[core] = features.numpy()
            probability, original_label = model.seg_head(features).softmax(dim=1).max(dim=1)
            base[core] = np.where(probability.numpy() >= .55, BASE_CLASSES[original_label.numpy()], 0)
    low, high = np.quantile(coords[:, 2], [.02, .98])
    height = (coords[:, 2] - low).clip(-.2, 6)
    z_normal = np.abs(normals[:, 2])
    geometry = np.column_stack((z_normal, height, (height / max(high - low, .5)).clip(-.1, 1.15)))
    return np.column_stack((embedding, geometry)).astype(np.float32), base


def extract(model, room_ids):
    (ROOT / "features").mkdir(exist_ok=True)
    for scan in room_ids:
        source = ROOT / "prepared" / f"{scan}.npz"
        output = ROOT / "features" / f"{scan}.npz"
        if not source.is_file() or output.is_file():
            continue
        time = perf_counter()
        with np.load(source) as cloud:
            selected = np.sort(np.random.default_rng(int(scan)).choice(len(cloud["xyz"]), min(8000, len(cloud["xyz"])), replace=False))
            coordinates = cloud["xyz"][selected]
            features, base = infer_features(model, coordinates, cloud["rgb"][selected])
            y = np.array([target(name) for name in cloud["names"][selected]], dtype=np.int64)
        np.savez_compressed(output, x=features, y=y, base=base)
        print(scan, "feature time", round(perf_counter() - time, 2), "labels", np.bincount(y[y >= 0], minlength=len(CLASSES)).tolist(), flush=True)


def combine(room_ids):
    rows = []
    usable = []
    for scan in room_ids:
        path = ROOT / "features" / f"{scan}.npz"
        if path.is_file():
            with np.load(path) as data:
                known = data["y"] >= 0
                if known.any():
                    rows.append(tuple(data[key][known] for key in ("x", "y", "base")))
                    usable.append(scan)
    if not rows:
        raise ValueError("No labeled scans for one split")
    return usable, tuple(np.concatenate(column) for column in zip(*rows))


def read_reviewed(path):
    coords, colors, labels, point_keys = [], [], [], set()
    with path.open(encoding="utf-8-sig", newline="") as stream:
        reader = csv.DictReader(stream)
        if reader.fieldnames != REVIEWED_HEADER:
            raise ValueError(f"{path}: expected a SubTerra scene training CSV")
        for row in reader:
            try:
                if None in row or None in row.values() or len(coords) == 120000:
                    raise ValueError("invalid columns or more than 120,000 rows")
                capture, source = (row[field].upper() for field in ("capture_id", "source_sha256"))
                index = int(row["point_index"])
                key = (capture, source, index)
                if index < 0 or key in point_keys or not all(re.fullmatch(r"[0-9A-F]{64}", h) for h in (capture, source)):
                    raise ValueError("invalid or duplicate source point")
                xyz = tuple(float(row[field]) for field in ("x_m", "y_m", "z_m"))
                if not all(np.isfinite(value) and abs(value) <= np.finfo(np.float32).max for value in xyz):
                    raise ValueError("invalid coordinates")
                rgb = [row[channel] for channel in "rgb"]
                rgb = tuple(map(int, rgb)) if any(rgb) else (128, 128, 128)
                if not all(0 <= value <= 255 for value in rgb):
                    raise ValueError("RGB values must be between 0 and 255")
            except (TypeError, ValueError) as error:
                raise ValueError(f"{path}:{reader.line_num}: {error}") from error
            point_keys.add(key)
            coords.append(xyz)
            colors.append(rgb)
            labels.append(REVIEWED_CLASSES.get(row["label"], -1))
    if len(coords) < 64 or not any(label >= 0 for label in labels):
        raise ValueError(f"{path}: need at least 64 context points and a reviewed label supported by this model")
    return np.asarray(coords, np.float32), np.asarray(colors, np.uint8), np.asarray(labels), {key[0] for key in point_keys}


def reviewed_features(model, paths):
    batches, used_captures = [], set()
    for path in paths:
        coords, colors, labels, captures = read_reviewed(path)
        if used_captures.intersection(captures):
            raise ValueError(f"{path}: a capture appears in an earlier CSV; use one reviewed export per capture")
        used_captures.update(captures)
        features, _ = infer_features(model, coords, colors)
        known = np.flatnonzero(labels >= 0)
        # Keep large project exports from dominating the external rooms in the training split.
        known = np.sort(np.random.default_rng(123).choice(known, min(len(known), 8000), replace=False))
        batches.append((features[known], labels[known]))
    return batches, len(used_captures)


def metrics(y, prediction):
    c = len(CLASSES)
    confusion = np.bincount(y * c + prediction, minlength=c*c).reshape(c, c)
    true, predicted, hits = confusion.sum(1), confusion.sum(0), confusion.diagonal()
    return {
        name: {"points": int(true[i]), "predicted": int(predicted[i]),
               "precision": round(float(hits[i] / predicted[i]), 4) if predicted[i] else None,
               "recall": round(float(hits[i] / true[i]), 4) if true[i] else None,
               "iou": round(float(hits[i] / (true[i] + predicted[i] - hits[i])), 4) if true[i] + predicted[i] else None}
        for i, name in enumerate(CLASSES)
    }


def accept_extension(features, classes, scores, thresholds, check_ceiling=True):
    accepted = (classes >= 7) & (scores[np.arange(len(classes)), classes] >= thresholds[classes])
    if check_ceiling:
        vertical_normal, height, relative_height = features[:, -3:].T
        upper_surface = (vertical_normal >= .65) & (height >= 1.65) & (relative_height >= .70)
        accepted &= (classes != 7) | upper_surface
    return accepted


def overlay(base, scores, features, thresholds, check_ceiling=True):
    prediction = scores.argmax(1)
    accepted = accept_extension(features, prediction, scores, thresholds, check_ceiling)
    return np.where(accepted, prediction, base)


def fit(reviewed=(), capture_count=0):
    training_rooms, (train_x, train_y, _) = combine(TRAIN)
    validation_rooms, (valid_x, valid_y, _) = combine(VALIDATION)
    test_rooms, (test_x, test_y, base_test) = combine(TEST)
    if reviewed:
        train_x = np.concatenate([train_x, *(features for features, _ in reviewed)])
        train_y = np.concatenate([train_y, *(labels for _, labels in reviewed)])
    mean, std = train_x.mean(0), train_x.std(0).clip(.001)
    x, y = torch.from_numpy((train_x - mean) / std), torch.from_numpy(train_y)
    xv = torch.from_numpy((valid_x - mean) / std)
    torch.manual_seed(123)
    layer = torch.nn.Linear(x.shape[1], len(CLASSES))
    weights = np.bincount(train_y, minlength=len(CLASSES)).clip(1).astype(np.float32) ** -.35
    class_weight = torch.from_numpy(weights / weights.mean())
    optimizer = torch.optim.AdamW(layer.parameters(), lr=.006, weight_decay=.025)
    best_score, best = -1, None
    for epoch in range(60):
        for indices in torch.randperm(len(x)).split(1024):
            loss = torch.nn.functional.cross_entropy(layer(x[indices]), y[indices], weight=class_weight)
            optimizer.zero_grad()
            loss.backward()
            optimizer.step()
        with torch.no_grad():
            current = metrics(valid_y, layer(xv).argmax(1).numpy())
        scored = [item["iou"] for name, item in current.items() if name != "other" and item["points"]]
        current_score = float(np.mean(scored))
        if current_score > best_score:
            best_score, best = current_score, (epoch, {key: value.detach().clone() for key, value in layer.state_dict().items()})
    selected_epoch, state = best
    layer.load_state_dict(state)
    with torch.no_grad():
        valid = layer(xv).softmax(1).numpy()
        test = layer(torch.from_numpy((test_x - mean) / std)).softmax(1).numpy()

    # Select extra-class acceptance using only validation, then assess on untouched rooms.
    thresholds = {}
    for i in (7, 8, 9):
        if not np.any(valid_y == i):
            continue
        best_f1, selected_threshold = -1, 1
        for threshold in np.arange(.3, .96, .05):
            accepted = (valid.argmax(1) == i) & (valid[:, i] >= threshold)
            tp = np.count_nonzero(accepted & (valid_y == i))
            size = np.count_nonzero(accepted)
            precision = tp / max(size, 1)
            f1 = 2 * tp / (size + np.count_nonzero(valid_y == i))
            if precision >= .65 and f1 > best_f1:
                best_f1, selected_threshold = f1, float(round(threshold, 2))
        if best_f1 > 0:
            thresholds[CLASSES[i]] = selected_threshold
    cutoff = np.asarray([thresholds.get(name, 1.01) for name in CLASSES])
    merged_test = overlay(base_test, test, test_x, cutoff, check_ceiling=False)
    guarded_test = overlay(base_test, test, test_x, cutoff)
    result = {
        "method": "Frozen PTv3 ScanNet-20 embedding and a trained linear head",
        "dataset": "SceneNN, downsampled annotations joined with measured RGB; unlabeled test points excluded",
        "train_scenes": training_rooms, "validation_scenes": validation_rooms, "test_scenes": test_rooms,
        "points": {"train": len(x), "validation": len(valid_y), "test": len(test_y)},
        "checkpoint_sha256": BASE_SHA, "selected_epoch": selected_epoch + 1,
        "baseline": metrics(test_y, base_test),
        "trained": metrics(test_y, test.argmax(1)),
        "base_with_new_classes": metrics(test_y, merged_test),
        "base_with_geometry_check": metrics(test_y, guarded_test),
        "thresholds_from_validation": thresholds,
    }
    if reviewed:
        counts = np.bincount(np.concatenate([labels for _, labels in reviewed]), minlength=len(CLASSES))
        result["reviewed_training"] = {"captures": capture_count, "points_by_class": dict(zip(CLASSES, counts.tolist()))}
    (ROOT / "metrics.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    np.savez_compressed(ROOT / "scene-head-pilot.npz", mean=mean, std=std, weight=state["weight"].numpy(),
                        bias=state["bias"].numpy(), classes=CLASSES, checkpoint_sha256=BASE_SHA,
                        thresholds=[thresholds.get(name, 1.01) for name in CLASSES])
    print(json.dumps(result, indent=2), flush=True)


def scan_features(model, path):
    directory = ROOT / "private-scan-preview"
    directory.mkdir(exist_ok=True)
    fingerprint = hashlib.sha256(path.read_bytes()).hexdigest()
    cache = directory / "features.npz"
    if cache.is_file():
        with np.load(cache) as data:
            if data["source"].item() == fingerprint:
                return data["coordinates"], data["features"], data["baseline"]
    with path.open("rb") as stream:
        vertices = read_vertices(stream)
    points = xyz(vertices)
    count = min(120000, len(points))
    selected = np.arange(count, dtype=np.int64) * len(points) // count
    coordinates = points[selected]
    features, base = infer_features(model, coordinates, rgb(vertices)[selected])
    np.savez_compressed(cache, source=fingerprint, coordinates=coordinates, features=features, baseline=base)
    print(f"User scan: cached {count} of {len(points)} points", flush=True)
    return coordinates, features, base


def load_head(path):
    with np.load(path, allow_pickle=False) as packet:
        head = {key: packet[key] for key in ("mean", "std", "weight", "bias", "thresholds")}
        if packet["checkpoint_sha256"].item() != BASE_SHA or packet["classes"].tolist() != CLASSES:
            raise ValueError("Head is incompatible with the pinned PTv3 checkpoint or class order")
    expected = {"mean": (67,), "std": (67,), "weight": (len(CLASSES), 67),
                "bias": (len(CLASSES),), "thresholds": (len(CLASSES),)}
    if any(head[key].shape != shape or not np.isfinite(head[key]).all() for key, shape in expected.items()):
        raise ValueError("Invalid classification head dimensions or values")
    if (head["std"] <= 0).any():
        raise ValueError("Invalid feature normalization")
    return head


def apply_to_scan(model, path, head_path):
    coordinates, features, base = scan_features(model, path)
    trained = load_head(head_path)
    values = ((features - trained["mean"]) / trained["std"]) @ trained["weight"].T + trained["bias"]
    confidence = torch.from_numpy(values).softmax(1).numpy()
    predicted = confidence.argmax(1)
    result = overlay(base, confidence, features, trained["thresholds"])
    palette = [
        [75, 76, 83], [142, 174, 240], [73, 189, 185], [232, 152, 76], [218, 97, 113],
        [193, 150, 234], [119, 214, 246], [248, 218, 121], [251, 110, 83], [112, 213, 135],
    ]
    paint = np.asarray(palette, dtype=np.uint8)
    directory = ROOT / "private-scan-preview"
    rows = np.empty(len(coordinates), dtype=np.dtype([("point", "<f4", (3,)), ("color", "u1", (3,))]))
    rows["point"] = coordinates
    rows["color"] = paint[result]
    with (directory / "scene-semantic-pilot.ply").open("wb") as stream:
        stream.write((
            "ply\nformat binary_little_endian 1.0\ncomment Subterra scan; units meters; Z up; local coordinates\n"
            "comment Experimental classification, not ground truth\n"
            f"element vertex {len(rows)}\nproperty float x\nproperty float y\nproperty float z\n"
            "property uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n"
        ).encode("ascii"))
        rows.tofile(stream)
    summary = {name: {"baseline": int((base == idx).sum()), "pilot": int((result == idx).sum()), "trained": int((predicted == idx).sum())}
               for idx, name in enumerate(CLASSES)}
    (directory / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    np.savez_compressed(directory / "colored-points.npz", coordinates=coordinates, baseline=base, candidate=result, palette=paint)
    print("User scan prediction counts (no annotations, not accuracy):", summary, flush=True)


def evaluate_new_rooms(room_ids, head_path):
    rooms, (x, y, base) = combine(room_ids)
    trained = load_head(head_path)
    scores = torch.from_numpy(((x - trained["mean"]) / trained["std"]) @ trained["weight"].T + trained["bias"]).softmax(1).numpy()
    cutoffs = trained["thresholds"]
    rec = {
        "rooms": rooms, "labeled_points": len(y),
        "baseline": metrics(y, base),
        "head_only": metrics(y, overlay(base, scores, x, cutoffs, check_ceiling=False)),
        "with_geometry_check": metrics(y, overlay(base, scores, x, cutoffs)),
    }
    (ROOT / "additional-metrics.json").write_text(json.dumps(rec, indent=2) + "\n", encoding="utf-8")
    print(rec, flush=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--scan", type=Path)
    parser.add_argument("--head", type=Path, default=PUBLISHED_HEAD, help="Head for prediction or evaluation")
    parser.add_argument("--reviewed-train", type=Path, nargs="+", default=[], help="Reviewed SubTerra CSV exports for the training split")
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--extract-only", action="store_true")
    modes.add_argument("--fit-only", action="store_true")
    modes.add_argument("--scan-only", action="store_true")
    modes.add_argument("--predict", action="store_true")
    modes.add_argument("--evaluate", nargs="+")
    args = parser.parse_args()
    if (args.predict or args.scan_only) and args.scan is None:
        parser.error("--scan is required for prediction")
    if args.reviewed_train and (args.predict or args.scan_only or args.extract_only or args.evaluate):
        parser.error("--reviewed-train requires fitting")
    torch.set_num_threads(4)
    model = None if args.fit_only and not args.reviewed_train else backbone(ROOT / "ptv3-scannet.pth")
    if args.predict:
        apply_to_scan(model, args.scan, args.head)
        return
    if args.scan_only:
        scan_features(model, args.scan)
        return
    if args.evaluate:
        extract(model, args.evaluate)
        evaluate_new_rooms(args.evaluate, args.head)
        return
    if not args.fit_only:
        extract(model, TRAIN + VALIDATION + TEST)
    if not args.extract_only:
        fit(*reviewed_features(model, args.reviewed_train))
        if args.scan:
            if model is None:
                model = backbone(ROOT / "ptv3-scannet.pth")
            apply_to_scan(model, args.scan, ROOT / "scene-head-pilot.npz")


if __name__ == "__main__":
    main()
