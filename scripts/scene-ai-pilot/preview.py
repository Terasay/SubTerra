from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFont


ROOT = Path(__file__).resolve().parents[2] / "artifacts" / "scene-training" / "private-scan-preview"
LABELS = ["Другое / не определено", "Стена", "Пол", "Стул", "Стол", "Дверь", "Окно", "Потолок", "Экран", "Доска"]
FONTS = Path("C:/Windows/Fonts")


def font(size, bold=False):
    return ImageFont.truetype(str(FONTS / ("segoeuib.ttf" if bold else "segoeui.ttf")), size)


def project(coords, width, height):
    x, y, z = coords.T
    angle = np.deg2rad(-24)
    view_x = x * np.cos(angle) + y * np.sin(angle)
    view_y = -x * np.sin(angle) + y * np.cos(angle)
    screen_z = z * .94 + view_y * .342
    camera_depth = view_y * .94 - z * .342
    keep = np.ones(len(coords), dtype=bool)
    for dimension in (x, y):
        low, high = np.quantile(dimension, [.004, .996])
        keep &= (dimension >= low) & (dimension <= high)
    points = np.column_stack((view_x[keep], -screen_z[keep]))
    origin = points.min(0)
    span = points.max(0) - origin
    scale = min((width - 42) / span[0], (height - 30) / span[1])
    points = (points - origin) * scale + (np.array((width, height)) - span * scale) / 2
    drawing_order = np.argsort(camera_depth[keep])[::-1]
    return np.rint(points[drawing_order]).astype(int), np.where(keep)[0][drawing_order]


def render_panel(coords, label, colored, width, height):
    image = Image.new("RGB", (width, height), "#10151E")
    drawing = ImageDraw.Draw(image)
    points, indices = project(coords, width, height)
    for (x, y), color in zip(points, colored[label[indices]].tolist()):
        drawing.rectangle((x, y, x+1, y+1), fill=tuple(color))
    return image


def main():
    with np.load(ROOT / "colored-points.npz") as data:
        coordinates = data["coordinates"]
        left = data["baseline"]
        right = data["candidate"]
        colors = data["palette"]
    image = Image.new("RGB", (1600, 760), "#171E2A")
    d = ImageDraw.Draw(image)
    text = "#F2F6FA"
    muted = "#BFCBDA"
    d.text((38, 27), "Разметка 3D-скана", fill=text, font=font(34, True))
    d.text((38, 74), f"{len(coordinates):,} точек · одинаковый ракурс · предложения моделей".replace(",", " "), fill=muted, font=font(20))
    for x, title, data in ((37, "Базовый PTv3", left), (806, "PTv3 с пробной корректировкой", right)):
        d.text((x, 120), title, fill=text, font=font(24, True))
        image.paste(render_panel(coordinates, data, colors, 754, 475), (x, 157))
    active = set(np.unique(left)) | set(np.unique(right))
    for row in (0, 1):
        xpos = 38
        for index in range(row*6, min(len(LABELS), (row+1)*6)):
            if index not in active:
                continue
            ypos = 657 + row * 37
            d.rounded_rectangle((xpos, ypos+3, xpos+18, ypos+21), radius=4, fill=tuple(colors[index].tolist()))
            d.text((xpos+25, ypos), LABELS[index], fill=text, font=font(18))
            xpos += 52 + int(d.textlength(LABELS[index], font=font(18)))
    image.save(ROOT / "comparison.png")


if __name__ == "__main__":
    main()
