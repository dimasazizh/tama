using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Game.Rendering.Characters;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace TAMA;

public sealed partial class LasgunMod
{
    private readonly record struct RifleAim(Vector3 Point, Vector3 Muzzle, string? Weapon)
    {
        public bool HipFire => ItemCatalog.Weapon(Weapon)?.AimPose == "hip";
    }
    private static readonly ConcurrentDictionary<CharacterId, RifleAim> RifleAims = new();

    private static void InstallRifleAim(ModContext context)
    {
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CombatSystem), "Aim"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(AimAtOpponent)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CombatSystem), "ChooseMode"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(ClearInactiveAim)));
        SafePatch.Apply(context.Harmony, AccessTools.Method(typeof(CharacterRenderer), "Repose"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(ApplyRifleAimDuringRepose)));
    }

    private static void AimAtOpponent(World world, int i, int t, CharacterCold cold)
    {
        var table = world.Characters;
        ref var next = ref table.Next[i];
        var target = table.Previous[t].Position;
        FaceOpponent(ref next, cold, target);
        SetRifleAim(world, table.IdOf(i), t, cold);
    }

    internal static void SetRifleAim(World world, CharacterId id, int targetSlot, CharacterCold cold)
    {
        string? weapon = cold.Fighter?.Crossbow?.Data.StringId;
        if (StyleFor(weapon) is not { } style) return;
        var table = world.Characters;
        var target = table.Previous[targetSlot].Position;
        RifleAims[id] = new RifleAim(target + Vector3.UnitY * CombatSystem.AimHeightOf(table.Cold(targetSlot)),
            style.Muzzle, weapon);
    }

    private static void ClearInactiveAim(World world, int i, ref CombatSlot s, bool fighting)
    {
        if (!s.Ranged || !fighting || s.RangedState == (byte)RangedStates.Closing)
            ClearRifleAim(world.Characters.IdOf(i));
    }

    internal static void ClearRifleAim(CharacterId id) => RifleAims.TryRemove(id, out _);

    private static IEnumerable<CodeInstruction> ApplyRifleAimDuringRepose(IEnumerable<CodeInstruction> source, ILGenerator generator)
    {
        var pose = AccessTools.Method(typeof(PoseScratch), nameof(PoseScratch.Pose),
            [typeof(BodyShapeData), typeof(ReadOnlySpan<ActiveLayer>), typeof(Span<Matrix4x4>),
                typeof(BonePose), typeof((float, float)), typeof(bool)]);
        var replacement = AccessTools.Method(typeof(LasgunMod), nameof(PoseAndAimRifle));
        var instructions = source.ToList();
        int index = pose is null || replacement is null ? -1 : instructions.FindIndex(instruction => instruction.Calls(pose));
        if (index < 0) return ApplyRifleAimAfterIk(instructions, generator);

        var loadLive = new CodeInstruction(OpCodes.Ldarg_1);
        loadLive.labels.AddRange(instructions[index].labels);
        instructions[index].labels.Clear();
        instructions[index].opcode = OpCodes.Call;
        instructions[index].operand = replacement;
        instructions.Insert(index, loadLive);
        return instructions;
    }

    private static IEnumerable<CodeInstruction> ApplyRifleAimAfterIk(List<CodeInstruction> instructions, ILGenerator generator)
    {
        // Meitou 0.36 separates pose sampling, terrain IK and skinning. Save the actual
        // layers and bone overrides from PoseDerived for the adjustment just before WriteSkin.
        var derived = AccessTools.Method(typeof(PoseScratch), "PoseDerived",
            [typeof(BodyShapeData), typeof(ReadOnlySpan<ActiveLayer>), typeof(BonePose), typeof((float, float)), typeof(bool)]);
        var writeSkin = AccessTools.Method(typeof(PoseScratch), "WriteSkin", [typeof(Span<Matrix4x4>)]);
        if (derived is null || writeSkin is null)
            throw new InvalidOperationException("CharacterRenderer.Repose no longer exposes PoseDerived and WriteSkin.");
        int poseIndex = instructions.FindIndex(instruction => instruction.Calls(derived));
        int skinIndex = instructions.FindIndex(instruction => instruction.Calls(writeSkin));
        if (poseIndex < 0 || skinIndex <= poseIndex)
            throw new InvalidOperationException("CharacterRenderer.Repose no longer calls the expected pose and skinning methods.");

        var layers = generator.DeclareLocal(typeof(ReadOnlySpan<ActiveLayer>));
        var overrides = generator.DeclareLocal(typeof(BonePose));
        var pitch = generator.DeclareLocal(typeof((float, float)));
        var unitMovement = generator.DeclareLocal(typeof(bool));
        var skin = generator.DeclareLocal(typeof(Span<Matrix4x4>));
        var aim = AccessTools.Method(typeof(LasgunMod), nameof(AdjustRifleAim));

        CodeInstruction[] beforeSkin =
        [
            new(OpCodes.Stloc, skin),
            new(OpCodes.Dup),
            new(OpCodes.Ldloc, layers),
            new(OpCodes.Ldloc, skin),
            new(OpCodes.Ldloc, overrides),
            new(OpCodes.Ldarg_1),
            new(OpCodes.Call, aim),
            new(OpCodes.Ldloc, skin)
        ];
        beforeSkin[0].labels.AddRange(instructions[skinIndex].labels);
        instructions[skinIndex].labels.Clear();
        instructions.InsertRange(skinIndex, beforeSkin);

        CodeInstruction[] beforePose =
        [
            new(OpCodes.Stloc, unitMovement),
            new(OpCodes.Stloc, pitch),
            new(OpCodes.Stloc, overrides),
            new(OpCodes.Stloc, layers),
            new(OpCodes.Ldloc, layers),
            new(OpCodes.Ldloc, overrides),
            new(OpCodes.Ldloc, pitch),
            new(OpCodes.Ldloc, unitMovement)
        ];
        beforePose[0].labels.AddRange(instructions[poseIndex].labels);
        instructions[poseIndex].labels.Clear();
        instructions.InsertRange(poseIndex, beforePose);
        return instructions;
    }

    private static void PoseAndAimRifle(PoseScratch scratch, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        Span<Matrix4x4> skin, BonePose? overrides, (float Neck, float Head) pitch, bool unitMovement,
        ref CharacterRenderer.Live live)
    {
        scratch.Pose(shape, layers, skin, overrides, pitch, unitMovement);
        AdjustRifleAim(scratch, layers, skin, overrides, ref live);
    }

    private static void AdjustRifleAim(PoseScratch scratch, ReadOnlySpan<ActiveLayer> layers,
        Span<Matrix4x4> skin, BonePose? overrides, ref CharacterRenderer.Live live)
    {
        if (!live.RangedDrawn || live.WeaponsHidden || overrides is not null || live.Anchor is not null) return;

        float aimWeight = 0f;
        float carryWeight = 0f;
        bool dodgeGrip = false;
        float fittedWeight = 0f;
        foreach (var layer in layers)
        {
            if (layer.Def.Clip.Name == BolterCarryAnimation.DodgeGripClip && layer.Weight > 0f)
            {
                dodgeGrip = true;
                aimWeight += layer.Weight;
            }
            if (BolterCarryAnimation.IsAimClip(layer.Def.Clip.Name))
                aimWeight += layer.Weight;
            if (BolterCarryAnimation.IsCarryClip(layer.Def.Clip.Name))
                carryWeight += layer.Weight;
            if (layer.Def.Clip.Name == BolterCarryAnimation.CombatCarryClip)
                fittedWeight += layer.Weight;
        }

        // CharacterFeed.DrawKey stores the world epoch in the top byte.
        long key = (live.Key & 0x00ff_ffff_ffff_ffffL) - 1;
        var id = new CharacterId((int)(key >> 32), unchecked((int)key));
        bool hasTarget = RifleAims.TryGetValue(id, out var aim);
        if (hasTarget && aim.HipFire)
        {
            aimWeight += fittedWeight;
            carryWeight -= fittedWeight;
            fittedWeight = 0f;
        }
        bool aiming = hasTarget && aimWeight > 0f && carryWeight < 1f;
        if (!aiming && carryWeight <= 0f) return;

        var rig = scratch.Rig;
        if (rig.Handle("Bip01 Spine2") is not { } chest || rig.Handle("Bip01 Prop2") is not { } rifle) return;
        var pivot = scratch.DerivedPosition[chest];
        var bore = Vector3.Transform(Vector3.UnitY, scratch.DerivedRotation[rifle]);
        var turn = Quaternion.Identity;

        float legacyCarryWeight = carryWeight - fittedWeight;
        if (legacyCarryWeight > 0f)
        {
            // Keep the reference arm motion, but lower the entire grip when the sampled barrel
            // rises above the carry angle. Rotating both hands and the weapon keeps them aligned.
            var level = new Vector3(bore.X, 0f, bore.Z);
            float levelLength = level.Length();
            float pitchFromLevel = MathF.Atan2(bore.Y, levelLength);
            const float maximumCarryPitch = -28f * (MathF.PI / 180f);
            if (levelLength > 0.01f && pitchFromLevel > maximumCarryPitch)
            {
                var axis = Vector3.Cross(Vector3.UnitY, level / levelLength);
                turn = Quaternion.CreateFromAxisAngle(axis, (pitchFromLevel - maximumCarryPitch) * Math.Min(legacyCarryWeight, 1f));
            }
        }

        if (aiming && Matrix4x4.Invert(live.World, out var modelFromWorld))
        {
            var muzzle = scratch.TagTransform(rifle, Matrix4x4.CreateTranslation(aim.Muzzle)).Translation;
            var target = Vector3.Transform(aim.Point, modelFromWorld);
            float blend = Math.Clamp(aimWeight, 0f, 1f) * (1f - Math.Clamp(carryWeight, 0f, 1f));
            if (aim.Weapon == RifleItems.BolterId || aim.HipFire || dodgeGrip)
            {
                // Rotate both arms around the shoulder line without bending the chest.
                // Hip aiming starts at the upper arms so the clavicles stay attached to the animated torso.
                if (rig.Handle(aim.HipFire ? "Bip01 L UpperArm" : "Bip01 L Clavicle") is { } leftShoulder &&
                    rig.Handle(aim.HipFire ? "Bip01 R UpperArm" : "Bip01 R Clavicle") is { } rightShoulder)
                {
                    var shoulderPivot = (scratch.DerivedPosition[leftShoulder] + scratch.DerivedPosition[rightShoulder]) * 0.5f;
                    var aimTurn = LimitedAimTurn(bore, muzzle, shoulderPivot, target, aim.HipFire ? 65f : 35f, blend);
                    TurnRifleSubtree(scratch, skin, leftShoulder, rightShoulder,
                        aimTurn, rifle, shoulderPivot);
                }
            }
            else
            {
                turn = LimitedAimTurn(bore, muzzle, pivot, target, ItemCatalog.Weapon(aim.Weapon)?.AimPose == "pistol" ? 75f : 20f, blend) * turn;
            }
        }

        if (turn != Quaternion.Identity)
            TurnRifleSubtree(scratch, skin, chest, rifle, turn);

    }

    private static void TurnRifleSubtree(PoseScratch scratch, Span<Matrix4x4> skin, int root, int secondRoot,
        Quaternion rotation, int thirdRoot = -1, Vector3? pivotOverride = null)
    {
        var rig = scratch.Rig;
        var pivot = pivotOverride ?? scratch.DerivedPosition[root];
        for (int bone = 0; bone < rig.BoneCount; bone++)
        {
            int parent = bone;
            while (parent >= 0 && parent != root && parent != secondRoot && parent != thirdRoot) parent = rig.Parent[parent];
            if (parent < 0) continue;
            scratch.DerivedPosition[bone] = pivot + Vector3.Transform(scratch.DerivedPosition[bone] - pivot, rotation);
            scratch.DerivedRotation[bone] = rotation * scratch.DerivedRotation[bone];
            skin[bone] = scratch.Offset(bone);
        }
    }

    private static Quaternion LimitedAimTurn(Vector3 bore, Vector3 muzzle, Vector3 pivot, Vector3 target,
        float limitDegrees, float weight)
    {
        var offset = muzzle - pivot;
        var destination = target - pivot;
        // Inside one rifle length, hold the authored shoulder pose. Fade tracking back in
        // across the next rifle length so a target crossing the muzzle cannot lever the hands up.
        float rifleLength = MathF.Max(offset.Length(), 0.01f);
        float tracking = Math.Clamp(destination.Length() / rifleLength - 1f, 0f, 1f);
        if (tracking <= 0f) return Quaternion.Identity;
        weight *= tracking;

        // Find the point on the barrel ray at the target's distance from the pivot.
        // Inside the muzzle's reach, sight from the shoulder to avoid reversing the arms.
        float along = Vector3.Dot(offset, bore);
        float reach = destination.LengthSquared() - (offset.LengthSquared() - along * along);
        float distance = reach >= 0f ? MathF.Sqrt(reach) - along : -1f;
        var from = distance >= 0f ? Vector3.Normalize(offset + distance * bore) : bore;
        var to = Vector3.Normalize(destination);
        float dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        var axis = Vector3.Cross(from, to);
        if (axis.LengthSquared() < 1e-8f) return Quaternion.Identity;

        float angle = MathF.Min(MathF.Acos(dot), limitDegrees * MathF.PI / 180f);
        return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), angle * weight);
    }
}
