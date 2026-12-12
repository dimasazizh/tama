"""Bake the supplied COLLADA assembly into the Prop2 coordinate system."""
from pathlib import Path
from zipfile import ZipFile
import xml.etree.ElementTree as ET

import numpy as np
from PIL import Image, ImageDraw

from convert_lasgun import ROOT, write_mesh_parts, write_texture

source = ROOT / "references/flamethrower-low-poly"
out = ROOT / "mod/Flamethrower"
out.mkdir(exist_ok=True)
with ZipFile(source / "source/model.zip") as archive:
    scene = ET.fromstring(archive.read("model/model.dae"))
for element in scene.iter():
    element.tag = element.tag.split("}")[-1]

materials = [m.get("id") for m in scene.findall(".//library_materials/material")]
atlas = Image.new("RGB", (1536, 1536))
for i, material in enumerate(materials):
    with Image.open(source / "textures" / (material + "_albedo.jpeg")) as image:
        atlas.paste(image.convert("RGB").resize((512, 512), Image.Resampling.LANCZOS),
                    (512 * (i % 3), 512 * (i // 3)))

geometries = {g.get("id"): g.find("mesh") for g in scene.findall(".//geometry")}
group = scene.find(".//visual_scene/node")
def matrix(node):
    return np.fromstring(node.findtext("matrix"), sep=" ").reshape(4, 4)

vertices, indices, faces = [], [], []
for node in group.findall("node"):
    transform = matrix(group) @ matrix(node)
    for instance in node.findall("instance_geometry"):
        mesh = geometries[instance.get("url")[1:]]
        tile = materials.index(instance.find(".//instance_material").get("target")[1:])
        arrays = {}
        for src in mesh.findall("source"):
            stride = int(src.find(".//accessor").get("stride"))
            arrays[src.get("id").split("-")[-1]] = np.fromstring(src.findtext("float_array"), sep=" ").reshape(-1, stride)
        pos = arrays["positions"] @ transform[:3, :3].T + transform[:3, 3]
        normal = arrays["normals"] @ np.linalg.inv(transform[:3, :3])
        normal /= np.maximum(np.linalg.norm(normal, axis=1, keepdims=True), 1.e-8)
        uv = arrays["tex0"].copy()
        uv[:, 0] = (tile % 3 + uv[:, 0]) / 3
        uv[:, 1] = (tile // 3 + 1 - uv[:, 1]) / 3
        # Wooden grip at (0,14,-26); barrel points along source +Z.
        local = np.column_stack((14-pos[:, 1], pos[:, 2]+26, -pos[:, 0])) * 0.085
        first = len(vertices)
        vertices.extend(np.column_stack((local, -normal[:, 1], normal[:, 2], -normal[:, 0], uv)))
        poly = mesh.find("polylist")
        assert all(x.get("offset") == "0" for x in poly.findall("input"))
        corners = iter(map(int, poly.findtext("p").split()))
        for count in map(int, poly.findtext("vcount").split()):
            ring = [next(corners) for _ in range(count)]
            for k in range(1, count-1):
                tri = [ring[0], ring[k], ring[k+1]]
                indices.extend(first+i for i in tri)
                u,v = uv[tri].mean(axis=0)
                faces.append((pos[tri,0].mean(), pos[tri], atlas.getpixel((int(u*1535),int(v*1535)))))
write_mesh_parts(out/"flamethrower.mesh", [("TAMA/Flamethrower", vertices, indices)])
from tempfile import TemporaryDirectory
with TemporaryDirectory() as tmp:
    path = Path(tmp)/"atlas.png"
    atlas.save(path)
    write_texture(path, out/"flamethrower.dds", 1024)
icon = Image.new("RGBA", (512,192))
draw = ImageDraw.Draw(icon)
for _, pts, colour in sorted(faces,key=lambda f:f[0]):
    draw.polygon([(int((z+119)*2.5), int((66-y)*2.5)) for x,y,z in pts], fill=colour)
icon.resize((256,96),Image.Resampling.LANCZOS).save(out/"flamethrower-icon.png")
