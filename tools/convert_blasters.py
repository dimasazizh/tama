"""Convert the supplied RG4D and DC-15A COLLADA scenes into held Ogre meshes."""
from io import BytesIO
from tempfile import TemporaryDirectory
from pathlib import Path
from zipfile import ZipFile
import xml.etree.ElementTree as ET

import numpy as np
from PIL import Image, ImageDraw
from convert_lasgun import ROOT, write_mesh_parts, write_texture
from convert_rifles import write_materials


def convert(name, archive, grip, forward, scale):
    folder = ROOT / "mod" / name
    folder.mkdir(exist_ok=True)
    scene = ET.fromstring(archive.read("model/model.dae"))
    for element in scene.iter():
        element.tag = element.tag.split("}")[-1]
    meshes = {g.get("id"): g.find("mesh") for g in scene.findall(".//geometry")}
    textures, parts, triangles = {}, [], []
    # Both assemblies are Y-up. Orient their barrel along attachment-local +Y.
    basis = np.array([[0,-1,0], forward, np.cross([0,-1,0], forward)])
    def visit(node, parent):
        matrix = np.fromstring(node.findtext("matrix"), sep=" ").reshape(4,4)
        transform = parent @ matrix
        for inst in node.findall("instance_geometry"):
            mesh = meshes[inst.get("url")[1:]]
            material = inst.find(".//instance_material").get("target")[1:]
            key = "TAMA/" + name + "/" + material
            image = next(p for p in archive.namelist() if p.lower().replace("-","_").endswith("/"+material.lower()+"_albedo.jpg"))
            tex = Image.open(BytesIO(archive.read(image))).convert("RGB")
            textures[key] = material + ".dds"
            with TemporaryDirectory() as tmp:
                path = Path(tmp)/"albedo.png"
                tex.save(path)
                write_texture(path, folder/textures[key], 1024)
            arrays = {}
            for src in mesh.findall("source"):
                stride = int(src.find(".//accessor").get("stride"))
                arrays[src.get("id")] = np.fromstring(src.findtext("float_array"), sep=" ").reshape(-1,stride)
            poly = mesh.find("polylist")
            inputs = {e.get("semantic"): e for e in poly.findall("input")}
            pos = arrays[mesh.find("vertices/input").get("source")[1:]]
            norm = arrays[inputs["NORMAL"].get("source")[1:]]
            uv = arrays[inputs["TEXCOORD"].get("source")[1:]]
            xyz = (pos @ transform[:3,:3].T + transform[:3,3] - grip) @ basis.T * scale
            norm = norm @ np.linalg.inv(transform[:3,:3]) @ basis.T
            norm /= np.maximum(1.e-8,np.linalg.norm(norm,axis=1,keepdims=True))
            stride = 1+max(int(e.get("offset")) for e in inputs.values())
            rows = np.fromstring(poly.findtext("p"),dtype=int,sep=" ").reshape(-1,stride)
            offsets = [int(inputs[k].get("offset")) for k in ("VERTEX","NORMAL","TEXCOORD")]
            vertices, indices, lookup = [], [], {}
            cursor = 0
            for count in map(int,poly.findtext("vcount").split()):
                ring = []
                for row in rows[cursor:cursor+count]:
                    k = tuple(row[offsets])
                    if k not in lookup:
                        a,b,c = k
                        lookup[k] = len(vertices)
                        vertices.append((*xyz[a],*norm[b],uv[c,0],1-uv[c,1]))
                    ring.append(lookup[k])
                cursor += count
                for i in range(1,count-1):
                    tri = [ring[0],ring[i],ring[i+1]]
                    indices.extend(tri)
                    v = np.array([vertices[j] for j in tri])
                    u,t = np.clip(v[:,6:].mean(axis=0),0,1)
                    triangles.append((v[:,:3],tex.getpixel((int(u*(tex.width-1)),int(t*(tex.height-1))))))
            parts.append((key,vertices,indices))
        for child in node.findall("node"):
            visit(child, transform)
    for node in scene.findall(".//visual_scene/node"):
        visit(node,np.eye(4))
    write_mesh_parts(folder/(name+".mesh"),parts)
    write_materials(folder/(name+".material"),textures)
    pts = np.concatenate([v[:,[1,0]] for v,_ in triangles])
    origin = pts.min(axis=0)
    size = np.ptp(pts,axis=0)
    zoom = min(500/size[0],240/size[1])
    icon = Image.new("RGBA",(512,256))
    draw = ImageDraw.Draw(icon)
    for v,colour in sorted(triangles,key=lambda item:item[0][:,2].mean()):
        xy=(v[:,[1,0]]-origin-size/2)*zoom+[256,128]
        draw.polygon(list(map(tuple,xy)),fill=colour)
    icon.resize((256,128),Image.Resampling.LANCZOS).save(folder/(name+"-icon.png"))
    nose=pts[pts[:,0]>pts[:,0].max()-0.035]
    print(name, "muzzle", nose[:,1].mean(),pts[:,0].max())

if __name__=="__main__":
    with ZipFile(ROOT/"references/rg4d-blaster-pistol-star-wars.zip") as src:
        with ZipFile(BytesIO(src.read("source/model.zip"))) as archive:
            convert("RG4D",archive,[0,-45,-166],[0,0,1],0.008)
    with ZipFile(ROOT/"references/star-wars-dc-15a/source/model.zip") as archive:
        convert("DC15A",archive,[-1.02,-0.18,0],[1,0,0],3.25)
