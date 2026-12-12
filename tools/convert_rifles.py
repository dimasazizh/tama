"""Convert the supplied Bolter OBJ and Stillpiercer Collada into Ogre assets."""

import subprocess
import xml.etree.ElementTree as ET
from collections import defaultdict
from zipfile import ZipFile

from convert_lasgun import ROOT, write_mesh_parts, write_texture


def geometry(positions, normals, uvs, faces, grip, scale, forward):
    vertices, indices, lookup = [], [], {}
    for face in faces:
        corners = []
        for p, n, uv in face:
            key = (p, n, uv)
            if key not in lookup:
                x, y, z = positions[p]
                nx, ny, nz = normals[n]
                u, v = uvs[uv][:2]
                lookup[key] = len(vertices)
                vertices.append(((grip[1] - y) * scale, forward * (x - grip[0]) * scale,
                                 forward * z * scale, -ny, forward * nx, forward * nz, u, 1 - v))
            corners.append(lookup[key])
        for i in range(1, len(corners) - 1):
            indices.extend((corners[0], corners[i], corners[i + 1]))
    return vertices, indices


def write_materials(output, materials):
    output.write_text("\n".join(
        f"material {name}\n{{\n    technique\n    {{\n        pass\n        {{\n"
        f"            texture_unit diffuseMap\n            {{\n                texture {texture}\n"
        "            }\n        }\n    }\n}\n"
        for name, texture in materials.items()
    ), encoding="ascii")


def convert_bolter():
    reference = ROOT / "references" / "bolter"
    output = ROOT / "mod" / "Bolter"
    output.mkdir(exist_ok=True)
    obj = subprocess.check_output([
        "tar", "-xOf", str(reference / "source" / "bolter sketchfab.rar"),
        "bolter sketchfab/Bolter_L.OBJ"
    ]).decode("latin-1")
    positions, normals, uvs = [], [], []
    groups = defaultdict(list)
    material = ""
    for line in obj.splitlines():
        kind, *values = line.split() or [""]
        if kind == "v":
            positions.append(tuple(map(float, values)))
        elif kind == "vn":
            normals.append(tuple(map(float, values)))
        elif kind == "vt":
            uvs.append(tuple(map(float, values)))
        elif kind == "usemtl":
            material = values[0]
        elif kind == "f":
            face = []
            for corner in values:
                p, uv, n = map(int, corner.split("/"))
                face.append((p - 1, n - 1, uv - 1))
            groups[material].append(face)

    materials = {
        "lambert3SG": ("dark", "Bolter_L_Metal_foncé_BaseColor.png"),
        "lambert4SG": ("gold", "Bolter_L_Or_BaseColor.png"),
        "blinn1SG": ("steel", "Bolter_L_Metal_BaseColor.png"),
    }
    parts, textures = [], {}
    for group, faces in groups.items():
        suffix, source = materials[group]
        name = f"TAMA/Bolter/{suffix}"
        texture = f"tama-bolter-{suffix}.dds"
        parts.append((name, *geometry(positions, normals, uvs, faces, (-124, -64), 0.024375, 1)))
        textures[name] = texture
        write_texture(reference / "textures" / source, output / texture, 512)
    write_mesh_parts(output / "tama-bolter.mesh", parts)
    write_materials(output / "tama-bolter.material", textures)


def convert_stillpiercer():
    reference = ROOT / "references" / "stillpiercer"
    output = ROOT / "mod" / "Stillpiercer"
    output.mkdir(exist_ok=True)
    with ZipFile(reference / "source" / "model.zip") as archive:
        collada = ET.fromstring(archive.read("stillpiercer1,3.dae"))
    mesh = collada.find(".//{*}geometry/{*}mesh")
    sources = {}
    for source in mesh.findall("{*}source"):
        stride = int(source.find(".//{*}accessor").get("stride"))
        values = list(map(float, source.find("{*}float_array").text.split()))
        sources[source.get("id")] = [tuple(values[i:i + stride]) for i in range(0, len(values), stride)]

    triangles = mesh.find("{*}triangles")
    inputs = {entry.get("semantic"): entry for entry in triangles.findall("{*}input")}
    positions = sources[mesh.find("{*}vertices/{*}input").get("source")[1:]]
    normals = sources[inputs["NORMAL"].get("source")[1:]]
    uvs = sources[inputs["TEXCOORD"].get("source")[1:]]
    offsets = [int(inputs[key].get("offset")) for key in ("VERTEX", "NORMAL", "TEXCOORD")]
    indices = list(map(int, triangles.find("{*}p").text.split()))
    corners = [tuple(indices[i + offset] for offset in offsets) for i in range(0, len(indices), 3)]
    faces = [corners[i:i + 3] for i in range(0, len(corners), 3)]
    vertices, indices = geometry(positions, normals, uvs, faces, (2.32, -0.50), 1.8, -1)

    name = "TAMA/Stillpiercer"
    texture = "tama-stillpiercer.dds"
    write_mesh_parts(output / "tama-stillpiercer.mesh", [(name, vertices, indices)])
    write_texture(reference / "textures" / "None_albedo.jpeg", output / texture, 1024)
    write_materials(output / "tama-stillpiercer.material", {name: texture})


if __name__ == "__main__":
    convert_bolter()
    convert_stillpiercer()
