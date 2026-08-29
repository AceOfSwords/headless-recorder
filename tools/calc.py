import sys
u, s, r, size, dur, frames = (float(x) for x in sys.argv[1:7])
print("%.2f %.0f %.1f %.2f" % (u + s, size * 8 / 1000 / dur, frames / r if r > 0 else 0, size / 1048576))
