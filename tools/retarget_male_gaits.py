"""Prepare combat gait and aim layers for both stock human skeletons."""
import argparse
import math
from pathlib import Path
import struct

BOLTER = Path(__file__).resolve().parents[1] / "mod/Bolter"
DIRECTIONS = ("f", "fr", "rr", "br", "b", "bl", "ll", "fl")
CLIPS = {f"tama_{mode}_loop_{d}" for mode in ("run", "walk", "crouch") for d in DIRECTIONS}
CLIPS.update("tama_sprint_loop_" + d for d in ("f", "fr", "fl"))
LEG_BONES = {"Thigh", "Calf", "Foot", "Toe0"}


def chunk(tag, payload):
    return struct.pack("<HI", tag, len(payload) + 6) + payload



def chunks(data, start):
    while start < len(data):
        tag, size = struct.unpack_from("<HI", data, start)
        if tag == 0x2000:  # Ogre excludes the bone name from its stored chunk length.
            size += data.index(b"\n", start + 6) - start - 5
        if size < 6 or start + size > len(data):
            raise ValueError(f"Invalid chunk at {start}")
        yield tag, data[start:start + size]
        start += size


def quat_mul(a, b):
    x, y, z, w = a
    i, j, k, r = b
    return (w*i + x*r + y*k - z*j, w*j - x*k + y*r + z*i,
            w*k + x*j - y*i + z*r, w*r - x*i - y*j - z*k)


def inverse(q):
    x, y, z, w = q
    norm = sum(v*v for v in q)
    return (-x/norm, -y/norm, -z/norm, w/norm)


def read_rig(path, wanted):
    data = path.read_bytes()
    start = data.index(b"\n") + 1
    prefix = bytearray(data[:start])
    names, rotations, parents, clips = {}, {}, {}, {}
    for tag, chunk in chunks(data, start):
        if tag in (0x1010, 0x2000, 0x3000):
            prefix.extend(chunk)
        if tag == 0x2000:
            end = chunk.index(b"\n", 6)
            handle, = struct.unpack_from("<H", chunk, end + 1)
            names[handle] = chunk[6:end].decode()
            rotations[handle] = struct.unpack_from("<4f", chunk, end + 15)
        elif tag == 0x3000:
            child, parent = struct.unpack_from("<HH", chunk, 6)
            parents[child] = parent
        elif tag == 0x4000:
            if not wanted:
                break
            name = chunk[6:chunk.index(b"\n", 6)].decode()
            if name in wanted:
                clips[name] = chunk

    def world_rotation(handle):
        if handle not in parents:
            return rotations[handle]
        return quat_mul(world_rotation(parents[handle]), rotations[handle])

    return prefix, names, {name: world_rotation(h) for h, name in names.items()}, clips


def neutral_upper_tracks(upper, names, bind):
    """Aiming tracks with the pelvis level and the spine counter-turned.

    The aim clip turns the pelvis toward the rifle while directional leg clips are retargeted in the
    neutral frame, so forward/back strides would run diagonally. Here the pelvis keeps its binding
    rotation and the spine absorbs the old pelvis rotation, leaving the torso, arms and weapon's
    world pose unchanged.
    """
    pelvis_bone, spine_bone = "Bip01 Pelvis", "Bip01 Spine"
    tracks = [track for _, track in chunks(upper, 0)]
    by_bone = {}
    for track in tracks:
        if struct.unpack_from("<HI", track, 0)[0] != 0x4100:
            raise ValueError("Expected a bone track")
        by_bone[names[struct.unpack_from("<H", track, 6)[0]]] = track
    if pelvis_bone not in by_bone or spine_bone not in by_bone:
        raise ValueError("Aim clip has no pelvis or spine track")

    def key_time(key):
        return struct.unpack_from("<f", key, 6)[0]

    def key_rotation(key):
        return struct.unpack_from("<4f", key, 10)

    def replace_rotations(track, rotation_of):
        out = bytearray(track[:8])
        index = 0
        for tag, key in chunks(track, 8):
            if tag == 0x4110:
                rotation = rotation_of(index, key)
                out.extend(chunk(0x4110, key[6:10] + struct.pack("<4f", *rotation) + key[26:]))
                index += 1
            else:
                out.extend(key)
        return out

    pelvis = [(key_time(key), key_rotation(key)) for _, key in chunks(by_bone[pelvis_bone], 8)]
    # bind holds each bone's model-space binding rotation; convert it to the spine's local one.
    spine_local = quat_mul(inverse(bind[pelvis_bone]), bind[spine_bone])
    spine_inverse = inverse(spine_local)

    def spine_rotation(_, key):
        pelvis_delta = min(pelvis, key=lambda entry: abs(entry[0] - key_time(key)))[1]
        rotation = quat_mul(quat_mul(quat_mul(spine_inverse, pelvis_delta), spine_local), key_rotation(key))
        length = math.sqrt(sum(v * v for v in rotation))
        return tuple(v / length for v in rotation)

    leveled = {
        pelvis_bone: replace_rotations(by_bone[pelvis_bone], lambda _, __: (0.0, 0.0, 0.0, 1.0)),
        spine_bone: replace_rotations(by_bone[spine_bone], spine_rotation),
    }
    result = bytearray()
    for track in tracks:
        bone = names[struct.unpack_from("<H", track, 6)[0]]
        result.extend(leveled.get(bone, track))
    return result


def transfer(stock_path, output_name):
    carry = "tama_stand_idle_loop"
    wanted = CLIPS | {carry}
    _, source_names, source_bind, clips = read_rig(BOLTER / "tama-fixed-rifle-female.skeleton", wanted)
    result, names, bind, stock = read_rig(stock_path, {"aimshoot"})
    prop_parent_basis = quat_mul(inverse(bind["Bip01 R Hand"]), source_bind["Bip01 R Hand"])
    handles = {name: h for h, name in names.items()}
    if clips.keys() != wanted:
        raise ValueError("Missing directional clip")
    for name, clip in clips.items():
        if name == carry and output_name == "tama-combat-female.skeleton":
            if any(names.get(h) != bone for h, bone in source_names.items()):
                raise ValueError("Female carry bone handles do not match")
            result.extend(clip)
            continue
        offset = clip.index(b"\n", 6) + 5
        tracks = bytearray()
        for tag, track in chunks(clip, offset):
            if tag != 0x4100:
                raise ValueError("Expected a bone track")
            bone = source_names[struct.unpack_from("<H", track, 6)[0]]
            if name != carry and bone.split()[-1] not in LEG_BONES:
                continue
            output = bytearray(track)
            struct.pack_into("<H", output, 6, handles[bone])
            basis = quat_mul(inverse(bind[bone]), source_bind[bone])
            key_offset = 8
            for tag, key in chunks(track, 8):
                if tag != 0x4110 or len(key) != 38:
                    raise ValueError("Expected a rotation and translation key")
                delta = struct.unpack_from("<4f", key, 10)
                rotation = quat_mul(quat_mul(basis, delta), inverse(basis))
                norm = math.sqrt(sum(v*v for v in rotation))
                struct.pack_into("<4f", output, key_offset + 10, *(v/norm for v in rotation))
                translation = struct.unpack_from("<3f", key, 26)
                if any(translation):
                    # Ogre translations are expressed in parent space.
                    origin = basis if bone != "Bip01 Prop2" else prop_parent_basis
                    moved = quat_mul(quat_mul(origin, (*translation, 0)), inverse(origin))
                    struct.pack_into("<3f", output, key_offset + 26, *moved[:3])
                key_offset += len(key)
            tracks.extend(output)
        result.extend(chunk(0x4000, name.encode() + b"\n" + clip[offset-4:offset] + tracks))

    aim = stock["aimshoot"]
    offset = aim.index(b"\n", 6) + 5
    upper = bytearray()
    standing_legs = bytearray()
    dodge_grip = bytearray()
    aim_time = struct.unpack_from("<f", aim, offset - 4)[0] / 2
    for _, track in chunks(aim, offset):
        bone = names[struct.unpack_from("<H", track, 6)[0]]
        if bone.split()[-1] in {"Clavicle", "UpperArm", "Forearm", "Hand", "Prop2"}:
            keys = [key for _, key in chunks(track, 8)]
            held = min(keys, key=lambda key: abs(struct.unpack_from("<f", key, 6)[0] - aim_time))
            dodge_grip.extend(chunk(0x4100, track[6:8] + chunk(0x4110, struct.pack("<f", 0) + held[10:])))
        if bone.split()[-1] not in LEG_BONES | {"Toe0Nub"}:
            upper.extend(track)
        else:
            standing_legs.extend(track)
    aim_fb = neutral_upper_tracks(upper, names, bind)
    for name, tracks in ((b"tama_aim_moving", upper), (b"tama_aim_moving_fb", aim_fb),
                         (b"tama_aim_legs_idle", standing_legs), (b"tama_dodge_grip", dodge_grip)):
        result.extend(chunk(0x4000, name + b"\n" + aim[offset-4:offset] + tracks))
    (BOLTER / output_name).write_bytes(result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("male_skeleton", type=Path)
    args = parser.parse_args()
    transfer(args.male_skeleton, "tama-fixed-rifle-male.skeleton")
    female = args.male_skeleton.parents[1] / "female_skeleton/female_skeleton.skeleton"
    transfer(female, "tama-combat-female.skeleton")
