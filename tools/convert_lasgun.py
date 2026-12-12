"""Convert the supplied Lasgun OBJ and base color into Meitou's Ogre assets."""

from io import BytesIO
from math import dist
from pathlib import Path
from struct import pack, pack_into

from PIL import Image, ImageDraw


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "references" / "lasgun"
OUTPUT = ROOT / "mod" / "Lasgun"
MODEL_SCALE = 12.8
GRIP_X = -0.20
GRIP_Y = -0.085


def chunk(kind, payload):
    return pack("<HI", kind, len(payload) + 6) + payload


def convert_mesh():
    positions, normals, uvs = [], [], []
    vertices, indices, vertex_lookup = [], [], {}
    for line in (SOURCE / "lasgun.obj").read_text().splitlines():
        kind, *values = line.split() or [""]
        if kind == "v":
            x, y, z = map(float, values)
            # The crossbow hand attachment aims along local +Y. Put the grip at its origin.
            positions.append(((GRIP_Y - y) * MODEL_SCALE, (x - GRIP_X) * MODEL_SCALE, z * MODEL_SCALE))
        elif kind == "vn":
            x, y, z = map(float, values)
            normals.append((-y, x, z))
        elif kind == "vt":
            u, v = map(float, values)
            uvs.append((u, 1 - v))
        elif kind == "f":
            face = []
            for corner in values:
                p, t, n = map(int, corner.split("/"))
                key = (p, t, n)
                if key not in vertex_lookup:
                    vertex_lookup[key] = len(vertices)
                    vertices.append((*positions[p - 1], *normals[n - 1], *uvs[t - 1]))
                face.append(vertex_lookup[key])
            for i in range(1, len(face) - 1):
                indices.extend((face[0], face[i], face[i + 1]))

    write_mesh("tama-lasgun.mesh", "TAMA/Lasgun", vertices, indices)


def write_mesh(filename, material, vertices, indices):
    write_mesh_parts(OUTPUT / filename, [(material, vertices, indices)])


def write_mesh_parts(path, parts):
    axes = list(zip(*(vertex[:3] for _, vertices, _ in parts for vertex in vertices)))
    radius = max(dist(vertex[:3], (0, 0, 0)) for _, vertices, _ in parts for vertex in vertices)
    bounds = chunk(0x9000, pack("<7f", *map(min, axes), *map(max, axes), radius))
    submeshes = b"".join(write_submesh(*part) for part in parts)
    mesh = pack("<H", 0x1000) + b"[MeshSerializer_v1.8]\n" + chunk(0x3000, b"\0" + submeshes + bounds)
    path.write_bytes(mesh)


def write_submesh(material, vertices, indices):
    declaration = b"".join(
        chunk(0x5110, pack("<5H", 0, element_type, semantic, offset, 0))
        for element_type, semantic, offset in ((2, 1, 0), (2, 4, 12), (1, 7, 24))
    )
    vertex_data = b"".join(pack("<8f", *vertex) for vertex in vertices)
    geometry = chunk(
        0x5000,
        pack("<I", len(vertices))
        + chunk(0x5100, declaration)
        + chunk(0x5200, pack("<HH", 0, 32) + chunk(0x5210, vertex_data)),
    )
    return chunk(
        0x4000,
        (material + "\n").encode("ascii")
        + pack("<?I?", False, len(indices), False)
        + pack(f"<{len(indices)}H", *indices)
        + geometry
        + chunk(0x4010, pack("<H", 4)),
    )
def convert_texture():
    write_texture(SOURCE / "textures" / "Lasgun_Base_Color.png", OUTPUT / "tama-lasgun.dds", 1024)


def write_texture(source_path, output_path, size):
    # Meitou reads held-item diffuse alpha as gloss. Keep the paint and metal matte.
    # Pillow's RGBA DDS payload is uncompressed BGRA.
    with Image.open(source_path) as source:
        image = source.convert("RGB").resize((size, size), Image.Resampling.LANCZOS).convert("RGBA")
    image.putalpha(8)
    levels = []
    while True:
        stream = BytesIO()
        image.save(stream, format="DDS")
        levels.append(stream.getvalue())
        if image.size == (1, 1):
            break
        image = image.resize((image.width // 2, image.height // 2), Image.Resampling.LANCZOS)
    header = bytearray(levels[0][:128])
    pack_into("<I", header, 8, 0x2100F)  # DDSD_MIPMAPCOUNT plus required RGB flags
    pack_into("<I", header, 28, len(levels))
    pack_into("<I", header, 108, 0x401008)  # DDSCAPS_TEXTURE, COMPLEX and MIPMAP
    output_path.write_bytes(header + b"".join(level[128:] for level in levels))


def draw_cell_icon(name, indicator):
    image = Image.new("RGBA", (32, 64))
    draw = ImageDraw.Draw(image)
    draw.rounded_rectangle((7, 8, 24, 57), radius=3, fill="#343a37", outline="#a6aaa1", width=2)
    draw.rectangle((11, 5, 20, 10), fill="#8a8571")
    draw.rectangle((11, 16, 20, 28), fill=indicator)
    draw.line((11, 39, 20, 39), fill="#8a8571", width=2)
    draw.line((11, 44, 20, 44), fill="#8a8571", width=2)
    image.save(OUTPUT / f"tama-{name}.png")


if __name__ == "__main__":
    convert_mesh()
    convert_texture()
    draw_cell_icon("overcharge-cell", "#f3a052")
