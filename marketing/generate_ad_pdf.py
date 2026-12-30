from __future__ import annotations

from pathlib import Path


PAGE_WIDTH = 612
PAGE_HEIGHT = 792

ROOT = Path(__file__).resolve().parents[1]
OUTPUT_PATH = ROOT / "marketing" / "lips-revival-advertisement.pdf"
COVER_PATH = ROOT / "LipsClone.Game" / "Assets" / "Songs" / "Selena Gomez &amp; The Scene - Naturally" / "cover.jpg"


def rgb(hex_color: str) -> tuple[float, float, float]:
    hex_color = hex_color.lstrip("#")
    return tuple(int(hex_color[index:index + 2], 16) / 255 for index in (0, 2, 4))


def fmt(value: float) -> str:
    if abs(value - round(value)) < 0.0001:
        return str(int(round(value)))
    return f"{value:.3f}".rstrip("0").rstrip(".")


def escape_pdf_text(value: str) -> str:
    return value.replace("\\", "\\\\").replace("(", "\\(").replace(")", "\\)")


def jpeg_size(path: Path) -> tuple[int, int]:
    data = path.read_bytes()
    if data[:2] != b"\xff\xd8":
        raise ValueError(f"{path} is not a JPEG file.")

    position = 2
    while position < len(data):
        while position < len(data) and data[position] == 0xFF:
            position += 1
        if position >= len(data):
            break

        marker = data[position]
        position += 1

        if marker in {0xD8, 0xD9}:
            continue

        if position + 2 > len(data):
            break

        segment_length = int.from_bytes(data[position:position + 2], "big")
        if segment_length < 2:
            break

        if 0xC0 <= marker <= 0xC3:
            if position + 7 > len(data):
                break
            height = int.from_bytes(data[position + 3:position + 5], "big")
            width = int.from_bytes(data[position + 5:position + 7], "big")
            return width, height

        position += segment_length

    raise ValueError(f"Could not determine JPEG dimensions for {path}.")


def measure_text(text: str, size: float, font: str) -> float:
    total = 0.0
    bold = "Bold" in font
    for character in text:
        if character == " ":
            total += 0.28
        elif character in "MW@#%&":
            total += 0.9
        elif character.isupper():
            total += 0.66
        elif character.isdigit():
            total += 0.56
        elif character in ".,:;!|":
            total += 0.22
        elif character in "-_/()[]":
            total += 0.33
        else:
            total += 0.52

    total *= size
    total *= 1.03 if bold else 0.98
    return total


def wrap_text(text: str, size: float, font: str, max_width: float) -> list[str]:
    words = text.split()
    lines: list[str] = []
    current = ""
    for word in words:
        candidate = word if not current else f"{current} {word}"
        if current and measure_text(candidate, size, font) > max_width:
            lines.append(current)
            current = word
        else:
            current = candidate
    if current:
        lines.append(current)
    return lines


class Canvas:
    def __init__(self, width: int, height: int) -> None:
        self.width = width
        self.height = height
        self.commands: list[str] = []

    def _y(self, top: float) -> float:
        return self.height - top

    def _rect_y(self, top: float, height: float) -> float:
        return self.height - top - height

    def raw(self, value: str) -> None:
        self.commands.append(value)

    def fill_rect(self, x: float, top: float, width: float, height: float, color: tuple[float, float, float]) -> None:
        self.raw(f"{fmt(color[0])} {fmt(color[1])} {fmt(color[2])} rg")
        self.raw(f"{fmt(x)} {fmt(self._rect_y(top, height))} {fmt(width)} {fmt(height)} re f")

    def stroke_rect(
        self,
        x: float,
        top: float,
        width: float,
        height: float,
        color: tuple[float, float, float],
        line_width: float = 1.0,
    ) -> None:
        self.raw(f"{fmt(color[0])} {fmt(color[1])} {fmt(color[2])} RG")
        self.raw(f"{fmt(line_width)} w")
        self.raw(f"{fmt(x)} {fmt(self._rect_y(top, height))} {fmt(width)} {fmt(height)} re S")

    def fill_and_stroke_rect(
        self,
        x: float,
        top: float,
        width: float,
        height: float,
        fill: tuple[float, float, float],
        stroke: tuple[float, float, float],
        line_width: float = 1.0,
    ) -> None:
        self.raw(f"{fmt(fill[0])} {fmt(fill[1])} {fmt(fill[2])} rg")
        self.raw(f"{fmt(stroke[0])} {fmt(stroke[1])} {fmt(stroke[2])} RG")
        self.raw(f"{fmt(line_width)} w")
        self.raw(f"{fmt(x)} {fmt(self._rect_y(top, height))} {fmt(width)} {fmt(height)} re B")

    def polygon(
        self,
        points: list[tuple[float, float]],
        fill: tuple[float, float, float] | None = None,
        stroke: tuple[float, float, float] | None = None,
        line_width: float = 1.0,
    ) -> None:
        if not points:
            return
        if fill is not None:
            self.raw(f"{fmt(fill[0])} {fmt(fill[1])} {fmt(fill[2])} rg")
        if stroke is not None:
            self.raw(f"{fmt(stroke[0])} {fmt(stroke[1])} {fmt(stroke[2])} RG")
            self.raw(f"{fmt(line_width)} w")

        first_x, first_top = points[0]
        self.raw(f"{fmt(first_x)} {fmt(self._y(first_top))} m")
        for x, top in points[1:]:
            self.raw(f"{fmt(x)} {fmt(self._y(top))} l")
        self.raw("h")
        if fill is not None and stroke is not None:
            self.raw("B")
        elif fill is not None:
            self.raw("f")
        else:
            self.raw("S")

    def line(
        self,
        x1: float,
        top1: float,
        x2: float,
        top2: float,
        color: tuple[float, float, float],
        line_width: float = 1.0,
    ) -> None:
        self.raw(f"{fmt(color[0])} {fmt(color[1])} {fmt(color[2])} RG")
        self.raw(f"{fmt(line_width)} w")
        self.raw(f"{fmt(x1)} {fmt(self._y(top1))} m {fmt(x2)} {fmt(self._y(top2))} l S")

    def circle(
        self,
        center_x: float,
        center_top: float,
        radius: float,
        fill: tuple[float, float, float] | None = None,
        stroke: tuple[float, float, float] | None = None,
        line_width: float = 1.0,
    ) -> None:
        kappa = 0.5522847498
        cx = center_x
        cy = self._y(center_top)
        control = radius * kappa
        if fill is not None:
            self.raw(f"{fmt(fill[0])} {fmt(fill[1])} {fmt(fill[2])} rg")
        if stroke is not None:
            self.raw(f"{fmt(stroke[0])} {fmt(stroke[1])} {fmt(stroke[2])} RG")
            self.raw(f"{fmt(line_width)} w")

        self.raw(f"{fmt(cx + radius)} {fmt(cy)} m")
        self.raw(
            f"{fmt(cx + radius)} {fmt(cy + control)} {fmt(cx + control)} {fmt(cy + radius)} {fmt(cx)} {fmt(cy + radius)} c"
        )
        self.raw(
            f"{fmt(cx - control)} {fmt(cy + radius)} {fmt(cx - radius)} {fmt(cy + control)} {fmt(cx - radius)} {fmt(cy)} c"
        )
        self.raw(
            f"{fmt(cx - radius)} {fmt(cy - control)} {fmt(cx - control)} {fmt(cy - radius)} {fmt(cx)} {fmt(cy - radius)} c"
        )
        self.raw(
            f"{fmt(cx + control)} {fmt(cy - radius)} {fmt(cx + radius)} {fmt(cy - control)} {fmt(cx + radius)} {fmt(cy)} c"
        )
        if fill is not None and stroke is not None:
            self.raw("B")
        elif fill is not None:
            self.raw("f")
        else:
            self.raw("S")

    def text(
        self,
        x: float,
        top: float,
        text: str | list[str],
        size: float,
        font: str,
        color: tuple[float, float, float],
        leading: float | None = None,
    ) -> None:
        lines = [text] if isinstance(text, str) else text
        leading = leading or size * 1.22
        baseline_y = self._y(top) - size
        self.raw("BT")
        self.raw(f"/{font} {fmt(size)} Tf")
        self.raw(f"{fmt(color[0])} {fmt(color[1])} {fmt(color[2])} rg")
        self.raw(f"{fmt(leading)} TL")
        self.raw(f"1 0 0 1 {fmt(x)} {fmt(baseline_y)} Tm")
        for index, line in enumerate(lines):
            if index > 0:
                self.raw("T*")
            self.raw(f"({escape_pdf_text(line)}) Tj")
        self.raw("ET")

    def centered_text(
        self,
        center_x: float,
        top: float,
        text: str,
        size: float,
        font: str,
        color: tuple[float, float, float],
    ) -> None:
        width = measure_text(text, size, font)
        self.text(center_x - width / 2, top, text, size, font, color)

    def image(self, name: str, x: float, top: float, width: float, height: float) -> None:
        self.raw("q")
        self.raw(f"{fmt(width)} 0 0 {fmt(height)} {fmt(x)} {fmt(self._rect_y(top, height))} cm")
        self.raw(f"/{name} Do")
        self.raw("Q")

    def stream(self) -> bytes:
        return "\n".join(self.commands).encode("latin-1")


class PDFWriter:
    def __init__(self) -> None:
        self.objects: list[bytes] = []

    def add_object(self, payload: bytes) -> int:
        self.objects.append(payload)
        return len(self.objects)

    def add_stream(self, payload: bytes, extra_dict: str = "") -> int:
        header = f"<< /Length {len(payload)}{extra_dict} >>\nstream\n".encode("latin-1")
        return self.add_object(header + payload + b"\nendstream")

    def build(self, root_id: int) -> bytes:
        output = bytearray(b"%PDF-1.4\n%\xff\xff\xff\xff\n")
        offsets = [0]
        for index, payload in enumerate(self.objects, start=1):
            offsets.append(len(output))
            output.extend(f"{index} 0 obj\n".encode("latin-1"))
            output.extend(payload)
            if not payload.endswith(b"\n"):
                output.extend(b"\n")
            output.extend(b"endobj\n")

        xref_start = len(output)
        output.extend(f"xref\n0 {len(self.objects) + 1}\n".encode("latin-1"))
        output.extend(b"0000000000 65535 f \n")
        for offset in offsets[1:]:
            output.extend(f"{offset:010d} 00000 n \n".encode("latin-1"))
        output.extend(
            f"trailer\n<< /Size {len(self.objects) + 1} /Root {root_id} 0 R >>\nstartxref\n{xref_start}\n%%EOF\n".encode(
                "latin-1"
            )
        )
        return bytes(output)


def draw_pill(canvas: Canvas, x: float, top: float, width: float, text_value: str, fill: str, stroke: str, text_color: str) -> None:
    canvas.fill_and_stroke_rect(x, top, width, 32, rgb(fill), rgb(stroke), 1.2)
    canvas.centered_text(x + width / 2, top + 8, text_value, 11, "F2", rgb(text_color))


def draw_preview_window(canvas: Canvas) -> None:
    gold = rgb("#E0B14D")
    coral = rgb("#CA274B")
    sky = rgb("#79B8FF")
    slate = rgb("#0D1A22")
    soft = rgb("#C7D1DA")
    dark = rgb("#071116")

    canvas.fill_and_stroke_rect(338, 112, 228, 458, rgb("#09151C"), gold, 1.6)
    canvas.fill_rect(338, 112, 228, 42, rgb("#0F2631"))
    canvas.fill_rect(354, 127, 48, 12, coral)
    canvas.fill_rect(412, 127, 72, 12, rgb("#153341"))
    canvas.fill_rect(496, 127, 48, 12, rgb("#153341"))

    canvas.text(358, 174, "Jukebox", 22, "F2", rgb("#FFF7E2"))
    canvas.text(358, 204, "Browse and preview songs from memory.", 11, "F1", soft)

    canvas.fill_and_stroke_rect(356, 228, 192, 28, rgb("#10232D"), rgb("#2A4A59"), 1)
    canvas.text(370, 236, "Filter the jukebox library", 10, "F3", rgb("#88A1B3"))

    row_top = 274
    songs = [
        ("Naturally", coral, True),
        ("City Lights", "#143746", False),
        ("Neon Echo", "#143746", False),
        ("Backbeat Hearts", "#143746", False),
        ("Midnight Signal", "#143746", False),
    ]
    for title, fill, selected in songs:
        fill_color = fill if isinstance(fill, tuple) else rgb(fill)
        canvas.fill_and_stroke_rect(356, row_top, 110, 38, fill_color, gold if selected else rgb("#27414E"), 1)
        canvas.text(366, row_top + 10, title, 10.5, "F2" if selected else "F1", rgb("#FFF7E2" if selected else "#D0D9DF"))
        row_top += 46

    canvas.fill_and_stroke_rect(478, 274, 70, 148, rgb("#111F27"), rgb("#31515F"), 1)
    canvas.text(491, 286, "LIVE", 9, "F2", coral)
    canvas.text(491, 308, ["Current lyric:", "Feel the room", "wake up"], 11, "F2", rgb("#FFF7E2"), 14)
    canvas.text(491, 364, ["Next lyric:", "watch the skyline", "light up"], 9.5, "F1", sky, 12)
    canvas.fill_rect(490, 402, 46, 8, rgb("#1F3844"))
    canvas.fill_rect(490, 402, 28, 8, coral)

    canvas.fill_and_stroke_rect(356, 446, 192, 98, rgb("#0F1B22"), rgb("#33505C"), 1)
    canvas.text(370, 458, "Gameplay", 15, "F2", rgb("#FFF7E2"))
    canvas.text(370, 482, ["FFmpeg-backed video, scoring lanes,", "and microphone tracking in one stage view."], 10.5, "F1", soft, 14)

    bar_x = 370
    bar_heights = [18, 32, 25, 42, 30, 20, 36, 14, 28, 44]
    for index, bar_height in enumerate(bar_heights):
        fill = coral if index % 3 == 0 else sky if index % 2 == 0 else gold
        canvas.fill_rect(bar_x + index * 14, 530 - bar_height, 8, bar_height, fill)

    canvas.circle(515, 492, 18, fill=rgb("#14242D"), stroke=gold, line_width=1.2)
    canvas.line(515, 509, 515, 532, gold, 2)
    canvas.line(505, 532, 525, 532, gold, 2)

    canvas.circle(536, 96, 20, fill=rgb("#14242D"), stroke=rgb("#FFFFFF"), line_width=1)
    canvas.circle(536, 96, 6, fill=coral)


def draw_page_one(canvas: Canvas) -> None:
    background = rgb("#05090D")
    navy = rgb("#08131A")
    blue = rgb("#123247")
    coral = rgb("#CA274B")
    coral_soft = rgb("#8E2037")
    gold = rgb("#E0B14D")
    ivory = rgb("#FFF7E2")
    sky = rgb("#79B8FF")
    soft = rgb("#B7C3CC")

    canvas.fill_rect(0, 0, PAGE_WIDTH, PAGE_HEIGHT, background)
    canvas.fill_rect(0, 0, PAGE_WIDTH, 90, navy)
    canvas.polygon([(0, 0), (270, 0), (130, 236), (0, 210)], fill=rgb("#111E26"))
    canvas.polygon([(372, 0), (612, 0), (612, 250), (510, 196)], fill=coral_soft)
    canvas.polygon([(0, 590), (235, 792), (0, 792)], fill=blue)
    canvas.fill_rect(0, 90, PAGE_WIDTH, 3, gold)

    for offset, radius, color in [(86, 3, gold), (104, 2, sky), (120, 2.8, ivory), (138, 1.8, sky), (154, 2.4, gold)]:
        canvas.circle(88 + offset, 94 + (offset % 18), radius, fill=color)

    canvas.text(50, 88, "KARAOKE REBUILT FOR DESKTOP STAGES", 11, "F2", gold)
    canvas.text(50, 124, "Lips Revival SDL", 36, "F2", ivory)
    canvas.text(
        50,
        170,
        [
            "Turn any room into a spotlight-ready stage.",
            "Fast browsing, live lyrics, and performance",
            "energy in one shell.",
        ],
        16,
        "F1",
        soft,
        20,
    )

    draw_pill(canvas, 50, 248, 124, "UltraStar Ready", "#0E212C", "#E0B14D", "#FFF7E2")
    draw_pill(canvas, 184, 248, 130, "Jukebox Preview", "#0E212C", "#79B8FF", "#DDEBFF")
    draw_pill(canvas, 50, 288, 118, "1-2 Singers", "#0E212C", "#CA274B", "#FFE1E8")
    draw_pill(canvas, 178, 288, 136, "Video Gameplay", "#0E212C", "#E0B14D", "#FFF7E2")

    features = [
        ("Search and cue songs instantly", "Memory-backed loading keeps the library ready so browse mode and jukebox mode feel immediate."),
        ("Keep vocals in sync with the room", "Chart calibration, microphone selection, and live lyric progress help each performance land cleanly."),
        ("Move from preview to performance", "Select a track, hear the preview, then jump into FFmpeg-backed gameplay with the same song context."),
    ]
    top = 356
    for title, description in features:
        canvas.fill_and_stroke_rect(50, top, 250, 102, rgb("#0C171D"), rgb("#1F3641"), 1)
        canvas.text(64, top + 14, title, 15, "F2", ivory)
        lines = wrap_text(description, 10.5, "F1", 214)
        canvas.text(64, top + 40, lines, 10.5, "F1", soft, 14)
        top += 116

    canvas.text(50, 710, ["Built to feel like a party app.", "Not a file browser."], 18, "F2", gold, 22)
    canvas.text(50, 752, "SDL menus bring the theater. Search, select, sing, repeat.", 12.5, "F1", ivory)

    draw_preview_window(canvas)

    canvas.fill_and_stroke_rect(330, 604, 236, 126, rgb("#0C171D"), gold, 1.5)
    canvas.text(348, 620, "Why teams keep this build open", 16, "F2", ivory)
    bullet_lines = [
        "Loads real UltraStar song folders",
        "Tracks lyrics and preview progress",
        "Supports keyboard-first navigation",
        "Keeps menu, browse, and gameplay in one flow",
    ]
    bullet_top = 650
    for line in bullet_lines:
        canvas.circle(352, bullet_top + 6, 3.5, fill=coral)
        canvas.text(364, bullet_top, line, 10.5, "F1", soft)
        bullet_top += 18


def draw_feature_tile(
    canvas: Canvas,
    x: float,
    top: float,
    width: float,
    height: float,
    title: str,
    body: str,
    fill: str,
    accent: str,
    text_color: str,
) -> None:
    canvas.fill_and_stroke_rect(x, top, width, height, rgb(fill), rgb(accent), 1.2)
    canvas.text(x + 16, top + 16, title, 13.5, "F2", rgb(text_color))
    lines = wrap_text(body, 9.8, "F1", width - 32)
    canvas.text(x + 16, top + 42, lines, 9.8, "F1", rgb(text_color), 13)


def draw_page_two(canvas: Canvas, include_cover: bool) -> None:
    ivory = rgb("#F5EFE3")
    ink = rgb("#0A1520")
    navy = rgb("#103148")
    coral = rgb("#CA274B")
    sky = rgb("#79B8FF")
    gold = rgb("#D7A73B")
    slate = rgb("#355464")
    paper = rgb("#FFF9EE")

    canvas.fill_rect(0, 0, PAGE_WIDTH, PAGE_HEIGHT, ivory)
    canvas.fill_rect(0, 0, PAGE_WIDTH, 84, ink)
    canvas.fill_rect(0, 84, 170, PAGE_HEIGHT - 84, navy)
    canvas.fill_rect(170, 84, 6, PAGE_HEIGHT - 84, coral)

    canvas.text(196, 62, "FROM SONG FOLDER TO SPOTLIGHT", 11, "F2", gold)
    canvas.text(196, 96, "Everything the room needs to sing", 30, "F2", ink)
    canvas.text(196, 138, ["This SDL build already covers the full karaoke loop:", "load songs, preview tracks, configure the room, and launch gameplay."], 14, "F1", slate, 18)

    step_top = 198
    steps = [
        ("1", "Load the library", "Scan UltraStar files, cache songs in memory, and keep cover art ready while the catalog builds."),
        ("2", "Browse or preview", "Use searchable browse mode and jukebox mode to filter titles, inspect media, and hear what is next."),
        ("3", "Tune the setup", "Pick microphones, set chart delay, adjust playback controls, and prepare the room before anyone sings."),
        ("4", "Launch performance", "Move into gameplay with lyrics, timing lanes, video playback, and score-driven stage energy."),
    ]
    for number, title, body in steps:
        canvas.circle(84, step_top + 18, 24, fill=paper, stroke=gold, line_width=2)
        canvas.centered_text(84, step_top + 8, number, 18, "F2", ink)
        canvas.text(122, step_top + 4, title, 15, "F2", paper)
        step_lines = wrap_text(body, 9.6, "F1", 124)
        canvas.text(122, step_top + 28, step_lines, 9.6, "F1", rgb("#D8E6F2"), 12.5)
        step_top += 122

    draw_feature_tile(
        canvas, 196, 214, 176, 104,
        "Jukebox tracking",
        "The app follows selected songs, lyric progress, and preview state so the browse screen feels alive instead of static.",
        "#FFF8EB", "#D7A73B", "#0A1520"
    )
    draw_feature_tile(
        canvas, 388, 214, 176, 104,
        "Two-player ready",
        "Player setup supports solo spotlight or duet showdowns, with microphone-aware labels and per-player flow.",
        "#FFF8EB", "#CA274B", "#0A1520"
    )
    draw_feature_tile(
        canvas, 196, 334, 176, 104,
        "Calibration built in",
        "Chart delay guidance and settings panels help the room feel synced before the crowd notices any drift.",
        "#FFF8EB", "#79B8FF", "#0A1520"
    )
    draw_feature_tile(
        canvas, 388, 334, 176, 104,
        "Demucs pipeline",
        "Generate accompaniment and vocal stems for songs that still need them, then reuse those outputs for cleaner playback.",
        "#FFF8EB", "#103148", "#0A1520"
    )

    canvas.fill_and_stroke_rect(196, 468, 176, 224, rgb("#0F2230"), rgb("#D7A73B"), 1.3)
    canvas.text(214, 486, "Current SDL milestone", 16, "F2", rgb("#FFF7E2"))
    milestone_lines = wrap_text(
        "Startup loading, menu navigation, player setup, song browsing, settings, jukebox preview, and gameplay all run through the shell today.",
        11,
        "F1",
        140,
    )
    canvas.text(214, 520, milestone_lines, 11, "F1", rgb("#D8E6F2"), 15)
    canvas.fill_rect(214, 616, 122, 10, rgb("#1E3E51"))
    canvas.fill_rect(214, 616, 96, 10, gold)
    canvas.text(214, 638, "Real features. Real song flow. Real stage energy.", 10.5, "F2", rgb("#FFF7E2"))

    canvas.fill_and_stroke_rect(388, 468, 176, 224, paper, coral, 1.3)
    canvas.text(406, 486, "Sample catalog vibe", 16, "F2", ink)
    if include_cover:
        canvas.fill_rect(422, 518, 108, 108, rgb("#E7DCC8"))
        canvas.image("Im1", 426, 522, 100, 100)
    else:
        canvas.fill_and_stroke_rect(426, 522, 100, 100, rgb("#E7DCC8"), rgb("#C9B8A0"), 1)
        canvas.text(446, 560, ["Cover", "art"], 15, "F2", slate, 18)
    canvas.text(406, 642, ["Use official art, background video,", "and linked audio straight from", "the song folder."], 10.5, "F1", slate, 14)

    canvas.fill_rect(196, 716, 368, 36, coral)
    canvas.text(214, 726, "Lips Revival SDL makes karaoke feel staged, searchable, and ready to sing.", 12, "F2", rgb("#FFF9EE"))


def build_pdf() -> bytes:
    include_cover = COVER_PATH.exists()
    cover_width = cover_height = 0
    cover_data = b""
    if include_cover:
        cover_width, cover_height = jpeg_size(COVER_PATH)
        cover_data = COVER_PATH.read_bytes()

    writer = PDFWriter()
    font_refs = {
        "F1": writer.add_object(b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
        "F2": writer.add_object(b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>"),
        "F3": writer.add_object(b"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Oblique >>"),
    }

    image_ref = None
    if include_cover:
        image_ref = writer.add_stream(
            cover_data,
            extra_dict=f" /Type /XObject /Subtype /Image /Width {cover_width} /Height {cover_height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
        )

    page_one = Canvas(PAGE_WIDTH, PAGE_HEIGHT)
    draw_page_one(page_one)
    page_two = Canvas(PAGE_WIDTH, PAGE_HEIGHT)
    draw_page_two(page_two, include_cover)

    page_one_stream = writer.add_stream(page_one.stream())
    page_two_stream = writer.add_stream(page_two.stream())

    font_resource = " ".join(f"/{name} {ref} 0 R" for name, ref in font_refs.items())
    xobject_resource = f" /XObject << /Im1 {image_ref} 0 R >>" if image_ref is not None else ""
    resource_dict = f"<< /Font << {font_resource} >>{xobject_resource} >>"

    pages_ref = writer.add_object(b"<< /Type /Pages /Count 2 /Kids [0 0 R 0 0 R] >>")
    page_one_ref = writer.add_object(
        f"<< /Type /Page /Parent {pages_ref} 0 R /MediaBox [0 0 {PAGE_WIDTH} {PAGE_HEIGHT}] /Resources {resource_dict} /Contents {page_one_stream} 0 R >>".encode(
            "latin-1"
        )
    )
    page_two_ref = writer.add_object(
        f"<< /Type /Page /Parent {pages_ref} 0 R /MediaBox [0 0 {PAGE_WIDTH} {PAGE_HEIGHT}] /Resources {resource_dict} /Contents {page_two_stream} 0 R >>".encode(
            "latin-1"
        )
    )

    writer.objects[pages_ref - 1] = f"<< /Type /Pages /Count 2 /Kids [{page_one_ref} 0 R {page_two_ref} 0 R] >>".encode("latin-1")
    catalog_ref = writer.add_object(f"<< /Type /Catalog /Pages {pages_ref} 0 R >>".encode("latin-1"))
    return writer.build(catalog_ref)


def main() -> None:
    OUTPUT_PATH.parent.mkdir(parents=True, exist_ok=True)
    OUTPUT_PATH.write_bytes(build_pdf())
    print(OUTPUT_PATH)


if __name__ == "__main__":
    main()
