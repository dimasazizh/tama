"""Convert the supplied static binary FBX into the Lasgun V2 Ogre assets."""

from dataclasses import dataclass
from struct import calcsize, unpack_from
from zlib import decompress

from convert_lasgun import ROOT, write_mesh_parts, write_texture
from convert_rifles import geometry


SOURCE = ROOT / "references" / "lasgun-v2"
OUTPUT = ROOT / "mod" / "LasgunV2"
MATERIAL = "TAMA/LasgunV2"
GRIP = (-0.78, -0.12)
MODEL_SCALE = 2.37


@dataclass
class Node:
    name: str
    values: list
    children: list

    def child(self, name):
        return next(node for node in self.children if node.name == name)


def read_fbx(path):
    data = path.read_bytes()
    if not data.startswith(b"Kaydara FBX Binary  \x00\x1a\x00") or unpack_from("<I", data, 23)[0] not in (7300, 7400):
        raise ValueError("Expected a binary FBX 7.3 or 7.4 reference")

    scalar_types = {"C": "?", "Y": "h", "I": "i", "F": "f", "D": "d", "L": "q"}
    array_types = {"b": "?", "c": "b", "i": "i", "l": "q", "f": "f", "d": "d"}

    def property_at(offset):
        kind = chr(data[offset])
        offset += 1
        if kind in scalar_types:
            fmt = "<" + scalar_types[kind]
            return unpack_from(fmt, data, offset)[0], offset + calcsize(fmt)
        if kind in array_types:
            count, encoding, size = unpack_from("<III", data, offset)
            offset += 12
            fmt = f"<{count}{array_types[kind]}"
            raw = data[offset:offset + size]
            return unpack_from(fmt, decompress(raw) if encoding else raw), offset + size
        if kind in ("R", "S"):
            size = unpack_from("<I", data, offset)[0]
            offset += 4
            raw = data[offset:offset + size]
            return (raw.decode("utf-8", errors="replace") if kind == "S" else raw), offset + size
        raise ValueError(f"Unsupported FBX property type {kind}")

    def nodes_at(offset, limit):
        nodes = []
        while offset + 13 <= limit:
            end, count, size, name_size = unpack_from("<IIIB", data, offset)
            if not end:
                break
            offset += 13
            name = data[offset:offset + name_size].decode("ascii")
            offset += name_size
            children_start = offset + size
            values = []
            for _ in range(count):
                value, offset = property_at(offset)
                values.append(value)
            nodes.append(Node(name, values, nodes_at(children_start, end)))
            offset = end
        return nodes

    return Node("", [], nodes_at(27, len(data)))


def convert():
    mesh = read_fbx(SOURCE / "source" / "TT2.fbx").child("Objects").child("Geometry")

    def y_up(values):
        # Bake the FBX mesh node's -90 degree X rotation. Scale is set by the in-game grip fit.
        return [(x, z, -y) for x, y, z in zip(values[::3], values[1::3], values[2::3])]

    positions = y_up(mesh.child("Vertices").values[0])
    normal_layer = mesh.child("LayerElementNormal")
    normals = y_up(normal_layer.child("Normals").values[0])
    uv_layer = mesh.child("LayerElementUV")
    uv_values = uv_layer.child("UV").values[0]
    uvs = list(zip(uv_values[::2], uv_values[1::2]))
    faces, face = [], []
    for point, normal, uv in zip(mesh.child("PolygonVertexIndex").values[0],
                                 normal_layer.child("NormalsIndex").values[0],
                                 uv_layer.child("UVIndex").values[0], strict=True):
        face.append((point if point >= 0 else ~point, normal, uv))
        if point < 0:
            faces.append(face)
            face = []

    vertices, indices = geometry(positions, normals, uvs, faces, GRIP, MODEL_SCALE, 1)
    OUTPUT.mkdir(exist_ok=True)
    write_mesh_parts(OUTPUT / "tama-lasgun-v2.mesh", [(MATERIAL, vertices, indices)])
    write_texture(SOURCE / "textures" / "TT2_Material.002_BaseColor.png",
                  OUTPUT / "tama-lasgun-v2.dds", 1024)


if __name__ == "__main__":
    convert()
