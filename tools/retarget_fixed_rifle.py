"""Run with Blender in background on references/TAMA Bolter Retarget.blend."""

import csv
import math
import struct
import sys
from pathlib import Path

import bpy
from mathutils import Quaternion, Vector

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / 'references/Animation GaspFix/_FixedRifle'
OUTPUT = ROOT / 'mod/Bolter'
FPS = 30
sys.path.insert(0, str(Path(__file__).resolve().parent))
from bolter_travel_pose import fit_travel_tracks

TRAVEL = {'tama_stand_idle_loop'} | {
    'tama_run_' + suffix for d in ('f', 'fr', 'rr', 'br', 'b', 'bl', 'll', 'fl')
    for suffix in (f'loop_{d}', f'stop_{d}_lfoot', f'stop_{d}_rfoot')
}


def chunk(tag, payload):
    return struct.pack('<HI', tag, len(payload) + 6) + payload


def skeleton_parts(path):
    data = path.read_bytes()
    start = data.index(b'\n') + 1
    prefix = bytearray(data[:start])
    handles = {}
    rotations = {}
    positions = {}
    parents = {}
    while start < len(data):
        tag, length = struct.unpack_from('<HI', data, start)
        if tag == 0x2000:
            end = data.index(b'\n', start + 6)
            length += end - (start + 6) + 1
            handle = struct.unpack_from('<H', data, end + 1)[0]
            handles[data[start + 6:end].decode()] = handle
            positions[handle] = Vector(struct.unpack_from('<3f', data, end + 3))
            x, y, z, w = struct.unpack_from('<4f', data, end + 15)
            rotations[handle] = Quaternion((w, x, y, z))
        if tag == 0x3000:
            child, parent = struct.unpack_from('<HH', data, start + 6)
            parents[child] = parent
        if length < 6 or start + length > len(data):
            raise ValueError(f'Invalid skeleton chunk at {start}')
        if tag in (0x1010, 0x2000, 0x3000):
            prefix.extend(data[start:start + length])
        start += length
    def world_rotation(handle):
        if handle in parents:
            return world_rotation(parents[handle]) @ rotations[handle]
        return rotations[handle]

    names = {h: name for name, h in handles.items()}
    rig = ({names[h]: names[p] for h, p in parents.items()},
           {names[h]: p for h, p in positions.items()},
           {names[h]: q for h, q in rotations.items()},
           {name: world_rotation(h) for name, h in handles.items()})
    return prefix, handles, rig


def local_rotation(bone):
    matrix = bone.matrix
    if bone.parent:
        matrix = bone.parent.matrix.inverted_safe() @ matrix
    return matrix.to_quaternion().normalized()


def rest_local_rotation(bone):
    matrix = bone.matrix_local
    if bone.parent:
        matrix = bone.parent.matrix_local.inverted_safe() @ matrix
    return matrix.to_quaternion().normalized()


def sample_reference(scene, source, target):
    fitted = bpy.data.actions['tama_bolter_lowready_female']
    target.animation_data.action = fitted
    frames = []
    for frame in range(1, 76):
        scene.frame_set(frame)
        frames.append((
            {bone.name: local_rotation(bone) for bone in source.pose.bones},
            {bone.name: bone.matrix_basis.copy() for bone in target.pose.bones},
        ))
    return frames


def main():
    scene = bpy.context.scene
    target = bpy.data.objects['Kenshi Female - Target rig']
    reference = bpy.data.objects['GaspFix - Source run rig']
    fitted = sample_reference(scene, reference, target)
    # Only the source FBX needs evaluation while sampling the library.
    for obj in list(scene.objects):
        if obj != target:
            bpy.data.objects.remove(obj, do_unlink=True)
    target.animation_data_clear()
    prefix, handles, rig = skeleton_parts(OUTPUT / 'tama-bolter-carry-female.skeleton')
    _, _, ogre_local, ogre_world = rig
    # Blender imports the Y-up skeleton into Z-up and may realign each edit bone.
    to_ogre = Quaternion((1, 0, 0), -math.pi / 2)
    axes = {name: orient.inverted() @ to_ogre @ target.data.bones[name].matrix_local.to_quaternion()
            for name, orient in ogre_world.items()}
    mapping = {
        'Pelvis': 'pelvis', 'Spine': 'spine_01', 'Spine1': 'spine_03',
        'Spine2': 'spine_05', 'Neck': 'neck_01', 'Head': 'head',
    }
    for target_side, source_side in [('L', 'l'), ('R', 'r')]:
        for target_bone, source_bone in [
            ('Thigh', 'thigh'), ('Calf', 'calf'), ('Foot', 'foot'), ('Toe0', 'ball'),
            ('Clavicle', 'clavicle'), ('UpperArm', 'upperarm'),
            ('Forearm', 'lowerarm'), ('Hand', 'hand'),
        ]:
            mapping[f'{target_side} {target_bone}'] = f'{source_bone}_{source_side}'
    mapping = {f'Bip01 {name}': source for name, source in mapping.items()}
    clips = sorted(path for path in SOURCE.rglob('*') if path.suffix.lower() == '.fbx')
    if len(clips) != 879:
        raise ValueError(f'Expected 879 reference FBXs, found {len(clips)}')
    index = []
    for path in clips:
        before = set(bpy.data.objects)
        bpy.ops.import_scene.fbx(filepath=str(path))
        imported = set(bpy.data.objects) - before
        source = next(obj for obj in imported if obj.type == 'ARMATURE')
        action = source.animation_data.action
        start, end = action.frame_range
        count = max(1, math.ceil(end - start))
        duration = count / FPS
        name = 'tama_' + path.stem.removeprefix('M_Neutral_').removesuffix('_Rifle').lower()
        tracks = {key: bytearray() for key in mapping}
        tracks['Bip01 Prop2'] = bytearray()
        leg_only = name == 'tama_walk_loop_f' or name in {
            f'tama_run_loop_{direction}' for direction in ('f', 'fl', 'fr', 'll', 'rr', 'bl', 'br', 'b')
        }
        if leg_only:
            # The aiming layer supplies the pelvis, torso, arms and weapon attachment.
            tracks = {key: track for key, track in tracks.items()
                      if key.split()[-1] in ('Thigh', 'Calf', 'Foot', 'Toe0')}
        for sample in range(count + 1):
            frame = min(end, start + sample)
            scene.frame_set(int(frame), subframe=frame % 1)
            source_fit, target_fit = fitted[round(sample / count * (len(fitted) - 1))]
            for key, track in tracks.items():
                position = (0, 0, 0)
                if key == 'Bip01 Prop2':
                    rotation = target_fit[key].to_quaternion()
                    position = target_fit[key].translation
                else:
                    bone = source.pose.bones[mapping[key]]
                    target_bone = target.data.bones[key]
                    upper = any(part in key for part in ('Clavicle', 'UpperArm', 'Forearm', 'Hand'))
                    baseline = source_fit[bone.name] if upper else rest_local_rotation(bone.bone)
                    delta = baseline.inverted() @ local_rotation(bone)
                    basis = target_bone.matrix_local.to_quaternion().inverted() @ bone.bone.matrix_local.to_quaternion()
                    rotation = basis @ delta @ basis.inverted()
                    if upper:
                        rotation = target_fit[key].to_quaternion() @ rotation
                rotation.normalize()
                rotation = axes[key] @ rotation @ axes[key].inverted()
                position = ogre_local[key] @ (axes[key] @ Vector(position))
                track.extend(chunk(0x4110, struct.pack('<8f', sample / FPS, rotation.x,
                                                        rotation.y, rotation.z, rotation.w, *position)))
        if name in TRAVEL and not leg_only:
            fit_travel_tracks(tracks, *rig)
        if name == 'tama_stand_idle_loop':
            tracks = {key: track for key, track in tracks.items()
                      if key.endswith(('Clavicle', 'UpperArm', 'Forearm', 'Hand', 'Prop2'))}
        payload = bytearray(name.encode() + b'\n' + struct.pack('<f', duration))
        for key, track in tracks.items():
            payload.extend(chunk(0x4100, struct.pack('<H', handles[key]) + track))
        prefix.extend(chunk(0x4000, payload))
        index.append((name, path.relative_to(SOURCE).as_posix(), f'{duration:.6f}'))
        for obj in imported:
            bpy.data.objects.remove(obj, do_unlink=True)
        if action.users == 0:
            bpy.data.actions.remove(action)
    with (OUTPUT / 'tama-fixed-rifle-index.tsv').open('w', encoding='utf-8', newline='') as file:
        writer = csv.writer(file, delimiter='\t')
        writer.writerow(('clip', 'source', 'seconds'))
        writer.writerows(index)
    (OUTPUT / 'tama-fixed-rifle-female.skeleton').write_bytes(prefix)
    print(f'Retargeted {len(index)} clips')


if __name__ == '__main__':
    main()
