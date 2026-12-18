# TAMA (弾)

**Tactical Aiming and Marksmanship Adjustments**

A framework for Kenshi's reworked ranged combat system featuring new ballistics, combat behavior, and weapon and ammo templates. Modder's are welcome to use and/or modify codes. No weapons are placed in-game. You need to spawn them from debug menu.

## Requirements

[MeitouClient 0.33.0 through 0.35.0](https://github.com/VlcekM/MeitouClient/releases)

## Moving and behavior in combat

Right-click the ground once to reposition selected fighters while they face and attack their current targets. Double right-click the same spot to disengage and move normally. Shift-right-click still queues a move. A third option for "RANGED" mode is introduced. It sets the character to always use ranged weapon even if engaged in melee.

## Weapon Templates

The standalone Lasgun uses the supplied OBJ, converted to an Ogre mesh with its base-color texture. It loads 100 shots per cell and prefers the standard Lasgun Power Cell. The draft Lasgun Overcharge Cell deals 25% more damage at 20% shorter range. Find all three items in the Meitou debug item catalog. Vendor stock and crafting recipes are pending.

**Lasgun V2** is a separate item in the debug catalog with dedicated Lasgun V2 Power Cells and Lasgun V2 Overcharge Cells and the same firing behavior as the Lasgun. It uses the supplied alternate FBX model and its own inventory icon.

The Bolter fires heavy slugs with a short yellow tracer. A Bolter Slug Drum loads 60 shots, fired individually at up to 1.65 shots per simulation second after aiming. The Stillpiercer is a long-range precision laser rifle with a longer red tracer. A Stillpiercer Focus Cell loads six shots, fired at up to 0.65 shots per simulation second. Its projectile is faster than the Bolter's and slower than the Lasgun's. All three rifles use the same tracer rendering method. Both rifles and their ammo are available in the debug item catalog.

The Melta Gun fires seven heat pulses per trigger pull, with one straight ahead and six spread around it. It produces a short orange flame cone instead of a tracer. A Melta Fuel Canister provides eight bursts. Give a character both items from the debug catalog to test spread, fuel use, and close-range damage. Run `py tools/convert_meltagun.py` with Pillow to regenerate its mesh and base-color texture.

## Build and install

Enable `TAMA.mod` in Meitou Launcher. This release uses new item IDs. Existing saves may need replacement weapons and ammunition from the debug catalog.

To build on GitHub, open **Actions → Build TAMA → Run workflow**. Leave the version blank to use `mod/meitou.json`, or enter a three-part version for the package. Download `TAMA-<version>.zip` from the run's **Artifacts** section and extract its `TAMA` folder into Kenshi's `mods` folder.

### Local build

1. With the .NET 11 SDK, run `dotnet build -c Release`. NuGet restores the publicized Meitou 0.33.0 references.
2. Create a folder named `TAMA` inside Kenshi's `mods` folder. Copy `TAMA.dll` and the contents of the repository's `mod` folder into it, preserving each weapon's asset folder. The FCS data file lets the launcher recognize the code mod, which registers the items at startup.
3. Enable TAMA in Meitou Launcher and launch MeitouClient 0.33.0 through 0.35.0.

For a smoke test, equip a stock crossbow and its normal bolts, enable Ranged, and attack a target at medium range at normal game speed. Check the cadence with a clear line of fire and verify that running out of bolts stops fire. Compare the effective Crossbows skill with and without gear that penalizes it.

For the Lasgun, give a character the weapon and one Power Cell through the debug item catalog. At medium range, check the tracer glow and how the rifle sits in the hands while aiming and on the back when stowed. Verify that the weapon stops after 100 shots. Repeat with an Overcharge Cell by itself.

To regenerate the packaged assets from `references/lasgun`, run `py tools/convert_lasgun.py` with Pillow installed. The converter contains the model scale and grip offset.
To regenerate the Lasgun V2 mesh and texture, run `py tools/convert_lasgun_v2.py` with Pillow installed.
To regenerate the Bolter and Stillpiercer meshes and textures, run `py tools/convert_rifles.py` with Pillow and a `tar` that can read RAR archives.

### Auto build
1. Open build.ps1.
2. Find `$destination.`
2. Replace `kenshi install folder` with your Kenshi installation full path in 
```powershell
$destination = 'kenshi install folder\mods\TAMA'
```
3. Run in powershell from root folder
   - __Auto deploy to Kenshi Mod folder__:
   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\build.ps1 -Deploy
   ```
   - __Create zip file__: 
   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\build.ps1 -Zip
   ```

## Ammo HUD and reloading

With the nightly native Meitou HUD enabled, selecting a character equipped with a TAMA ranged weapon shows its name and icon above the command panel. In **Edit HUD Layout**, drag **Weapon ammo** to move it independently of the command panel. Meitou saves its placement with the layout. The counter reads **loaded shots / reserve shots**. Reserve includes compatible primary and alternate ammunition in the character's inventory and worn backpack. A partially used cell contributes its remaining charges.

The stocked weapons use the crossbow reload animation and their configured reload times. Firing resumes after the reload completes if the character is still attacking.

## Editing weapons and ammunition

Edit `catalog.json` before compiling TAMA. The assembly embeds this file. Each primary or alternate ammo ID belongs to one weapon. The RG4D and DC-15A each take their own Power Pack, and the Flamethrower takes a Flamethrower Fuel Tank. Add entries under `weapons` and `ammo` using unique, stable FCS IDs. Put each weapon's files directly inside its own folder under `mod/`. Asset paths are relative to that directory, for example `RG4D/RG4D-icon.png`.

| Group | Editable fields |
| --- | --- |
| Both item types | Name, description, PNG icon, inventory width and height in cells, weight in kg, value |
| Weapon assets | Mesh, optional material ID and texture, aim pose (rifle, hip, pistol), carry pose (lowReady, pistol), muzzle offset in attachment-local coordinates |
| Weapon combat | Minimum and maximum base damage, range, projectile speed, spread in degrees, perfect accuracy skill, high-quality value, magazine capacity in shots, charges per shot, primary and alternate ammo IDs |
| Weapon timing | Rounds per second, burst size (zero disables bursts), pause after each burst in seconds, fastest and slowest reload in seconds, instant reload toggle |
| Weapon visuals | Projectile type (bolter, lasgun, flamer, melta), trail start and end widths, lifetime in seconds, projectile RGBA, light RGB and radius, flash effect, variant count and RGB tint, optional impact effect |
| Weapon audio | Firing WAV paths selected randomly per shot, optional reload WAV played when the magazine is filled |
| Ammo | Inventory stack limit, backpack stack limit (null inherits the bag bonus), charges per unit, damage and range multipliers, optional live projectile mesh |
| Shared effects | Firing pitch variation in cents (down, neutral, up), flame burst duration, flame radius growth per unit of distance, burning per second, extra cone projectiles and cone half-angle in degrees |

Damage, range, projectile speed and spread each take two values for the low and high weapon quality endpoints. A reload transfers up to the magazine capacity from the carried ammo. For example, a 100-charge RG4D Power Pack can supply six full 16-shot RG4D magazines and four more shots. Existing saved ammo instances retain their serialized charges.

## Credits
Lasgun - "Lasgun" (https://skfb.ly/6VCDq) by D3 is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Bolter - "bolter sketchfab" (https://skfb.ly/6WGPE) by kevin lauretta is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Stillpiercer - "Stillpiercer" (https://skfb.ly/6xRIV) by Artem Goyko is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Warhammer 40K Lasgun - "WARHAMMER 40K LASGUN" (https://skfb.ly/pHAYC) by leoxx300 is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Melta - "Meltagun" (https://skfb.ly/prFKX) by rudolfs is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Bolter - "Warhammer-40k-bolt-rifle" (https://skfb.ly/pqE6I) by Kaiser-E is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Flamer - "heavy flammer warhammer 40k" (https://skfb.ly/pIpoW) by leoxx300 is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Plasma gun - "Warhammer 40.000 - Plasma Gun" (https://skfb.ly/p8Os6) by Iñaki "nani" Zabalgoitia is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Weapon Animations - https://www.fab.com/listings/509f8c0a-3eb8-46cb-bda9-3cf1a48d6aa0?lang=en  
Blaster rifle - "E-11 Blaster Rifle - Star Wars" (https://skfb.ly/opxpY) by Quiznos323 is licensed under CC Attribution-NonCommercial-ShareAlike (http://creativecommons.org/licenses/by-nc-sa/4.0/).  
Autogun - "Warhammer 40.000 Autogun" (https://skfb.ly/oUYwL) by TaurWing is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Flamethrower - "Flamethrower Low Poly" (https://skfb.ly/orCTI) by Shaz is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
Star Wars DC-15a - "Star Wars DC-15a" (https://skfb.ly/6GqEr) by LarsH. is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  
dc-17 blaster pistol - "dc-17 blaster pistol" (https://skfb.ly/onVyp) by Dagustna is licensed under Creative Commons Attribution-NonCommercial (http://creativecommons.org/licenses/by-nc/4.0/).  
RG4D Blaster Pistol - "RG4D Blaster Pistol - Star Wars" (https://skfb.ly/6TFpM) by ForkyForklift is licensed under Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).  