"""Retarget the held _FixedPistol pose to the two human aim rigs."""
from pathlib import Path
import struct
import numpy as np
from convert_lasgun_v2 import read_fbx
from retarget_male_gaits import BOLTER, chunk, chunks, read_rig, quat_mul, inverse

def unit(v):
    return np.asarray(v)/np.linalg.norm(v)

def euler(angles):
    q = (0,0,0,1)
    for axis, angle in zip(np.eye(3),np.deg2rad(angles)/2):
        q = quat_mul((* (axis*np.sin(angle)),np.cos(angle)),q)
    return q

def rotate(q,v):
    return np.array(quat_mul(quat_mul(q,(*v,0)),inverse(q))[:3])

def toward(a,b):
    a,b = unit(a),unit(b)
    if np.dot(a,b)<-0.99999:
        axis = np.eye(3)[np.argmin(np.abs(a))]
        return (*unit(np.cross(a,axis)),0)
    return unit((*np.cross(a,b),1+np.dot(a,b)))

def source_positions(tree, frame=None, *, rest=False, rotations=False):
    objects = {n.values[0]:n for n in tree.child("Objects").children if n.values}
    links = [n.values for n in tree.child("Connections").children]
    positions, world = {}, {}
    def pose(i):
        if i in world: return world[i]
        node = objects[i]
        props = {p.values[0]:p.values[4:] for p in node.child("Properties70").children}
        pos = list(props.get("Lcl Translation",[0,0,0]))
        rot = list(props.get("Lcl Rotation",[0,0,0]))
        for field,values in [] if rest else [("Lcl Translation",pos),("Lcl Rotation",rot)]:
            layer = next((e[1] for e in links if e[2]==i and e[-1]==field),None)
            for e in links:
                if e[2]==layer and objects[e[1]].name=="AnimationCurve":
                    keys=objects[e[1]].child("KeyValueFloat").values[0]
                    values["XYZ".index(e[-1][-1])] = keys[len(keys)//2 if frame is None else min(frame,len(keys)-1)]
        parent=next((e[2] for e in links if e[0]=="OO" and e[1]==i and e[2] in objects and objects[e[2]].name=="Model"),None)
        pp,pq=pose(parent) if parent is not None else (np.zeros(3),(0,0,0,1))
        world[i]=(pp+rotate(pq,pos),quat_mul(pq,euler(rot)))
        positions[node.values[1].split("\0")[0]]=world[i] if rotations else world[i][0]
        return world[i]
    for i,node in objects.items():
        if node.name=="Model" and node.values[1].split("\0")[0].startswith(("thigh_","hand_","lowerarm_","upperarm_","middle_01","index_03","weapon_r","head")):
            pose(i)
    return positions

def basis(right,up):
    up=unit(up)
    right=unit(right-np.dot(right,up)*up)
    return np.column_stack((right,up,np.cross(right,up)))

def export(path,output,source_rest,source_pose,carry_frames):
    prefix,names,_,clips=read_rig(path,{"tama_aim_moving"})
    parents,bind,delta,keys={},{},{},{}
    for tag,b in chunks(prefix,prefix.index(b"\n")+1):
        if tag==0x2000:
            h,*values=struct.unpack_from("<H7f",b,b.index(b"\n",6)+1)
            bind[h]=(np.array(values[:3]),values[3:])
        elif tag==0x3000:
            child,parent=struct.unpack_from("<HH",b,6)
            parents[child]=parent
    clip=clips["tama_aim_moving"]
    off=clip.index(b"\n",6)+5
    length=struct.unpack_from("<f",clip,off-4)[0]
    for _,track in chunks(clip,off):
        h=struct.unpack_from("<H",track,6)[0]
        frames=[struct.unpack_from("<8f",k,6) for _,k in chunks(track,8)]
        key=min(frames,key=lambda k:abs(k[0]-length/2))
        delta[h]=key[1:5]
        keys[h]=np.array(key[5:])
    handles={name:h for h,name in names.items()}
    def pose(h):
        pp,pq=pose(parents[h]) if h in parents else (np.zeros(3),(0,0,0,1))
        pos,rot=bind[h]
        return pp+rotate(pq,pos+keys.get(h,0)),quat_mul(pq,quat_mul(rot,delta.get(h,(0,0,0,1))))
    def at(name):return pose(handles["Bip01 "+name])[0]
    baseline = delta.copy()
    def fit_carry(src):
        delta.update(baseline)
        transform=basis(at("R Thigh")-at("L Thigh"),[0,1,0]) @ basis(src["thigh_r"]-src["thigh_l"],[0,0,1]).T
        prop=handles["Bip01 Prop2"]
        def turn(h,a,b):
            world=pose(h)[1]
            local=quat_mul(quat_mul(inverse(world),toward(a,b)),world)
            delta[h]=unit(quat_mul(delta[h],local))
        # Keep a small amount of the reference stride in the raised arm.
        upper = unit(transform @ (src["lowerarm_r"] - src["upperarm_r"]))
        lower = unit(transform @ (src["hand_r"] - src["lowerarm_r"]))
        shoulder = handles["Bip01 R UpperArm"]
        elbow = handles["Bip01 R Forearm"]
        wrist = handles["Bip01 R Hand"]
        up = np.array([0., 1., 0.])
        shoulder_line = at("R UpperArm") - at("L UpperArm")
        right = unit(shoulder_line - up * np.dot(shoulder_line, up))
        forward = np.cross(up, right)
        upper_goal = 0.32 * right - 0.93 * up + 0.26 * forward + 0.08 * upper
        lower_goal = 0.10 * right + 0.94 * up + 0.30 * forward + 0.08 * lower
        turn(shoulder, at("R Forearm") - at("R UpperArm"), upper_goal)
        turn(elbow, at("R Hand") - at("R Forearm"), lower_goal)
        bore = unit(0.99 * up + 0.12 * forward + 0.04 * lower)
        turn(wrist, rotate(pose(prop)[1], [0,1,0]), bore)
        # With the muzzle raised, the sights face back toward the shooter.
        # RG4D local -X is the top of the gun. Resolve twist about the bore explicitly.
        back = -forward
        desired_top = unit(back - bore * np.dot(back, bore))
        top = rotate(pose(prop)[1], [-1,0,0])
        twist = np.arctan2(np.dot(bore, np.cross(top, desired_top)), np.dot(top, desired_top))
        roll = (* (bore * np.sin(twist / 2)), np.cos(twist / 2))
        world = pose(wrist)[1]
        local = quat_mul(quat_mul(inverse(world), roll), world)
        delta[wrist] = unit(quat_mul(delta[wrist], local))
        assert np.dot(rotate(pose(prop)[1], [-1,0,0]), desired_top) > 0.999
        assert np.dot(rotate(pose(prop)[1], [0,1,0]), bore) > 0.999
        midline = (at("R UpperArm") + at("L UpperArm")) * 0.5
        muzzle = pose(prop)[0] + rotate(pose(prop)[1], [-0.68, 3.396, 0])
        for point in (at("R Forearm"), at("R Hand"), pose(prop)[0], muzzle):
            assert np.dot(point - midline, right) > 0.4 * np.dot(shoulder_line, right)
    # Transfer world-space changes from the source bind pose in parent-first order.
    # Align differing bind limb directions once; the sampled animation supplies all swing and twist.
    to_model = euler((-90,0,0))
    def model(v):
        return rotate(to_model,v)
    mapping = [("Spine","spine_01","spine_03","Spine1"),("Spine1","spine_03","spine_05","Spine2"),
               ("Spine2","spine_05","neck_01","Neck"),("Neck","neck_01","head","Head"),
               ("Head","head",None,None)]
    for side in ("L","R"):
        for bone,child,source,tip in [("Clavicle","UpperArm","clavicle","upperarm"),
                                      ("UpperArm","Forearm","upperarm","lowerarm"),
                                      ("Forearm","Hand","lowerarm","hand"),("Hand",None,"hand",None)]:
            mapping.append((side+" "+bone,source+"_"+side.lower(),tip+"_"+side.lower() if tip else None,
                            side+" "+child if child else None))
    saved_keys = keys.copy()
    keys.clear()
    delta.clear()
    rest_pose = {h:pose(h) for h in handles.values()}
    def orient(h,q):
        parent = pose(parents[h])[1]
        delta[h] = unit(quat_mul(inverse(quat_mul(parent,bind[h][1])),q))
    for bone,source,tip,child in mapping:
        h = handles["Bip01 "+bone]
        src_pos,src_bind = source_rest[source]
        ref_rot = source_pose[source][1]
        change = quat_mul(quat_mul(to_model,quat_mul(ref_rot,inverse(src_bind))),inverse(to_model))
        bind_alignment = (0,0,0,1)
        if child:
            bone_axis = rest_pose[handles["Bip01 "+child]][0]-rest_pose[h][0]
            bind_alignment = toward(bone_axis,model(source_rest[tip][0]-src_pos))
        orient(h,quat_mul(change,quat_mul(bind_alignment,rest_pose[h][1])))
    # Fit only the attachment. The source has a right-hand weapon socket but no gun mesh.
    prop = handles["Bip01 Prop2"]
    wrist = handles["Bip01 R Hand"]
    socket_offset = model(source_pose["weapon_r"][0]-source_pose["hand_r"][0])
    scale = np.linalg.norm(at("R Hand")-at("R Forearm")) / np.linalg.norm(source_pose["hand_r"][0]-source_pose["lowerarm_r"][0])
    bore = unit(model(source_pose["index_03_r"][0]-source_pose["hand_r"][0]))
    # Kenshi's hands have rigid fingers. Align the hand length and palm face
    # separately; matching wrist rotation alone leaves the palms cupped upward.
    grip = at("R Hand") + socket_offset * scale
    lateral = unit(at("R Hand") - at("L Hand"))
    lateral = unit(lateral - bore * np.dot(lateral,bore))
    for side, sign in [("R",-1),("L",1)]:
        hand = handles["Bip01 "+side+" Hand"]
        forearm = handles["Bip01 "+side+" Forearm"]
        fingers = unit(rest_pose[hand][0] - rest_pose[forearm][0])
        palm = np.array([0.,-1.,0.])
        palm = unit(palm - fingers*np.dot(palm,fingers))
        target = unit(bore + sign * 0.40 * lateral) if side=="R" else unit(grip-at("L Hand"))
        inward = sign * lateral
        inward = unit(inward - target*np.dot(inward,target))
        swing = toward(fingers,target)
        face = rotate(swing,palm)
        roll = np.arctan2(np.dot(target,np.cross(face,inward)),np.dot(face,inward))
        twist = (* (target*np.sin(roll/2)),np.cos(roll/2))
        orient(hand,quat_mul(twist,quat_mul(swing,rest_pose[hand][1])))
    # Compensate for the wrist roll so the pistol keeps its existing sight line and socket position.
    keys[prop] = rotate(inverse(pose(wrist)[1]), socket_offset*scale)-bind[prop][0]
    orient(prop,toward([0,1,0],bore))
    top = rotate(pose(prop)[1],[-1,0,0])
    up = np.array([0.,1.,0.])
    angle = np.arctan2(np.dot(bore,np.cross(top,up)),np.dot(top,up))
    orient(prop,quat_mul((* (bore*np.sin(angle/2)),np.cos(angle/2)),pose(prop)[1]))
    assert np.dot(rotate(pose(prop)[1],[0,1,0]),bore)>0.999
    tracks=b"".join(chunk(0x4100,struct.pack("<H",h)+chunk(0x4110,struct.pack("<8f",0,*q,*keys.get(h,(0,0,0))))) for h,q in delta.items())
    aim = chunk(0x4000,b"tama_pistol_aim\n"+struct.pack("<f",1)+tracks)
    keys = saved_keys
    carry = {h:bytearray() for h in keys if names[h] in {"Bip01 R Clavicle","Bip01 R UpperArm","Bip01 R Forearm","Bip01 R Hand","Bip01 Prop2"}}
    # Solve the travel overlay without the aiming torso: only these five tracks are exported.
    baseline = {h:baseline[h] for h in carry}
    keys = {h:keys[h] for h in carry}
    delta.clear()
    for time,positions in carry_frames:
        fit_carry(positions)
        for h,track in carry.items():
            track.extend(chunk(0x4110,struct.pack("<8f",time,*delta[h],*keys[h])))
    tracks = b"".join(chunk(0x4100,struct.pack("<H",h)+track) for h,track in carry.items())
    output.write_bytes(prefix + aim + chunk(0x4000,b"tama_pistol_carry\n"+struct.pack("<f",carry_frames[-1][0])+tracks))

if __name__=="__main__":
    folder = BOLTER.parents[1]/"references/Animation GaspFix/_FixedPistol"
    idle = read_fbx(folder/"Idle/M_Neutral_Stand_Idle_Loop_Pistol.FBX")
    source_rest = source_positions(idle,rest=True,rotations=True)
    source_pose = source_positions(idle,150,rotations=True)
    run = read_fbx(folder/"Run/M_Neutral_Run_Loop_F_Pistol.FBX")
    times = next(n for n in run.child("Objects").children if n.name=="AnimationCurve").child("KeyTime").values[0]
    carry = [(t/46186158000,source_positions(run,i)) for i,t in enumerate(times)]
    # Close the authored travel cycle at the same hand position as its first sample.
    carry[-1] = (carry[-1][0],carry[0][1])
    for sex,file in [("male","tama-fixed-rifle-male.skeleton"),("female","tama-combat-female.skeleton")]:
        export(BOLTER/file,BOLTER.parent/"RG4D"/("pistol-"+sex+".skeleton"),source_rest,source_pose,carry)
