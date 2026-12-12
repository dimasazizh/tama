"""Bake the reference Melta Gun's static FBX parts into one textured Ogre mesh."""

from math import cos, radians, sin, sqrt

from convert_lasgun import ROOT, write_mesh_parts, write_texture
from convert_lasgun_v2 import read_fbx
from convert_rifles import geometry


SOURCE = ROOT / "references" / "meltagun"
OUTPUT = ROOT / "mod" / "MeltaGun"
MATERIAL = "TAMA/MeltaGun"


def read_parts():
    fbx = read_fbx(SOURCE / "source" / "meltagun_full.fbx")
    objects = {node.values[0]: node for node in fbx.child("Objects").children}
    connections = {node.values[1]: node.values[2] for node in fbx.child("Connections").children
                   if node.values[0] == "OO" and objects[node.values[1]].name in ("Geometry", "Model")}
    for identifier, mesh in objects.items():
        if mesh.name != "Geometry":
            continue
        model_id = connections[identifier]
        if connections[model_id] != 0:
            raise ValueError("Expected top-level Melta Gun mesh parts")
        properties = {node.values[0]: node.values[4:] for node in objects[model_id].child("Properties70").children}
        translation = properties.get("Lcl Translation", (0, 0, 0))
        scale = properties.get("Lcl Scaling", (1, 1, 1))
        angles = [radians(value) for value in properties.get("Lcl Rotation", (0, 0, 0))]
        sx, sy, sz = map(sin, angles)
        cx, cy, cz = map(cos, angles)

        def rotate(vector):
            x, y, z = vector
            y, z = cx * y - sx * z, sx * y + cx * z
            x, z = cy * x + sy * z, -sy * x + cy * z
            return cz * x - sz * y, sz * x + cz * y, z

        def triples(values):
            return zip(values[::3], values[1::3], values[2::3])

        positions = []
        for vertex in triples(mesh.child("Vertices").values[0]):
            rotated = rotate([coordinate * factor for coordinate, factor in zip(vertex, scale)])
            positions.append(tuple(coordinate + offset for coordinate, offset in zip(rotated, translation)))
        normal_layer = mesh.child("LayerElementNormal")
        normals = []
        for normal in triples(normal_layer.child("Normals").values[0]):
            direction = rotate([coordinate / factor for coordinate, factor in zip(normal, scale)])
            magnitude = sqrt(sum(coordinate * coordinate for coordinate in direction))
            normals.append(tuple(coordinate / magnitude for coordinate in direction))

        uv_layer = mesh.child("LayerElementUV")
        uv_values = uv_layer.child("UV").values[0]
        uvs = list(zip(uv_values[::2], uv_values[1::2]))
        normal_indices = normal_layer.child("NormalsIndex").values[0]
        uv_indices = uv_layer.child("UVIndex").values[0]
        per_vertex = normal_layer.child("MappingInformationType").values[0] == "ByVertice"
        faces, face = [], []
        for corner, encoded_point in enumerate(mesh.child("PolygonVertexIndex").values[0]):
            point = encoded_point if encoded_point >= 0 else ~encoded_point
            face.append((point, normal_indices[point if per_vertex else corner], uv_indices[corner]))
            if encoded_point < 0:
                faces.append(face)
                face = []
        yield positions, normals, uvs, faces


def convert():
    vertices, indices = [], []
    for part in read_parts():
        # The FBX assembly faces +X. Match the rifle hand attachment and place the grip at its origin.
        part_vertices, part_indices = geometry(*part, (-20, -8), 0.152, 1)
        indices.extend(index + len(vertices) for index in part_indices)
        vertices.extend(part_vertices)

    OUTPUT.mkdir(exist_ok=True)
    write_mesh_parts(OUTPUT / "tama-meltagun.mesh", [(MATERIAL, vertices, indices)])
    write_texture(SOURCE / "textures" / "meltagun_full_meltagun_BaseColor.png",
                  OUTPUT / "tama-meltagun.dds", 1024)


if __name__ == "__main__":
    convert()
