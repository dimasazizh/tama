"""Generate the Bolter's tapered +Z tracer and additive head halo."""
from math import cos, exp, pi, sin
from pathlib import Path

from PIL import Image
from convert_lasgun import write_mesh_parts

OUT = Path(__file__).resolve().parents[1] / "mod/Bolter"
# The leading tip is the origin. The tail extends back along the flight path.
rings = [(-12, 0.012), (-8, 0.10), (-2, 0.23), (-0.75, 0.46), (-0.3, 0.37), (0, 0.012)]
vertices, indices = [], []
sides = 16
for ring, (y, radius) in enumerate(rings):
    for i in range(sides):
        a = 2 * pi * i / sides
        vertices.append((radius*cos(a), -radius*sin(a), y, cos(a), -sin(a), 0, (y+12)/12, 0.5))
        if ring:
            lo = (ring-1)*sides
            j = (i+1) % sides
            indices.extend((lo+i, lo+i+sides, lo+j, lo+j, lo+i+sides, lo+j+sides))
for i in range(1, sides-1):
    last = (len(rings)-1)*sides
    indices.extend((0,i,i+1,last,last+i+1,last+i))
write_mesh_parts(OUT/'tama-bolter-tracer.mesh', [('TAMA/BolterTracer',vertices,indices)])

core = Image.new('RGB', (128,4))
for x in range(core.width):
    t = x/(core.width-1)
    color = (round(135+120*t),round(18+231*t**3),round(4+226*t**13))
    for y in range(core.height):
        core.putpixel((x,y),color)
core.save(OUT/'tama-bolter-tracer.png')
halo = Image.new('RGBA',(64,64))
for y in range(64):
    for x in range(64):
        r2 = ((x-31.5)/31.5)**2 + ((y-31.5)/31.5)**2
        halo.putpixel((x,y),(255,round(55+155*exp(-12*r2)),35,round(165*exp(-5*r2)*max(0,1-r2))))
halo.save(OUT/'tama-bolter-tracer-halo.png')
