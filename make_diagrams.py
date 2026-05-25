"""
Draw Wikipedia-style Petri net diagrams and save as PNG.
Places = circles, Transitions = thick black bars, Tokens = filled dots, Arcs = arrows.
"""

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import matplotlib.patches as mpatches
from matplotlib.patches import FancyArrowPatch
import numpy as np
import os

OUT = r"c:\Semperis\vibeworkflow\docs\diagrams"
os.makedirs(OUT, exist_ok=True)

BG   = "#1E1E2E"
WHITE = "#FFFFFF"
BLACK = "#000000"
PLACE_FACE = "#FFFFFF"
TRANS_FACE = "#333355"   # dark blue-grey bar
TOKEN_COL  = "#000000"
ARROW_COL  = "#CCCCCC"
LABEL_COL  = "#DDDDEE"
FIRE_COL   = "#89B4FA"   # blue highlight for enabled/fired transitions

PLACE_R = 0.28   # radius of place circle
TRANS_W = 0.12   # half-width of transition bar
TRANS_H = 0.38   # half-height of transition bar


def setup(w=8, h=3.2):
    fig, ax = plt.subplots(figsize=(w, h))
    fig.patch.set_facecolor(BG)
    ax.set_facecolor(BG)
    ax.set_aspect("equal")
    ax.axis("off")
    return fig, ax


def place(ax, cx, cy, tokens=0, label="", label_below=True, r=PLACE_R):
    circle = plt.Circle((cx, cy), r, linewidth=2,
                         edgecolor=WHITE, facecolor=PLACE_FACE, zorder=3)
    ax.add_patch(circle)
    if tokens == 1:
        ax.plot(cx, cy, "o", color=TOKEN_COL, markersize=10, zorder=4)
    elif tokens > 1:
        # arrange dots in a small cluster
        offsets = [(-0.08, 0), (0.08, 0)] if tokens == 2 else [(-0.08, 0.07), (0.08, 0.07), (0, -0.09)]
        for dx, dy in offsets[:tokens]:
            ax.plot(cx + dx, cy + dy, "o", color=TOKEN_COL, markersize=7, zorder=4)
    if label:
        yo = -r - 0.18 if label_below else r + 0.15
        ax.text(cx, cy + yo, label, color=LABEL_COL, fontsize=11,
                ha="center", va="top" if label_below else "bottom",
                fontweight="bold", zorder=5)


def transition(ax, cx, cy, label="", label_right=False, highlight=False):
    col = FIRE_COL if highlight else WHITE
    rect = mpatches.FancyBboxPatch(
        (cx - TRANS_W, cy - TRANS_H), 2 * TRANS_W, 2 * TRANS_H,
        boxstyle="square,pad=0", linewidth=1.5,
        edgecolor=col, facecolor=col, zorder=3)
    ax.add_patch(rect)
    if label:
        if label_right:
            ax.text(cx + TRANS_W + 0.12, cy, label, color=LABEL_COL, fontsize=11,
                    ha="left", va="center", fontweight="bold", zorder=5)
        else:
            ax.text(cx, cy - TRANS_H - 0.18, label, color=LABEL_COL, fontsize=11,
                    ha="center", va="top", fontweight="bold", zorder=5)


def arrow(ax, x1, y1, x2, y2, color=ARROW_COL):
    ax.annotate("", xy=(x2, y2), xytext=(x1, y1),
                arrowprops=dict(arrowstyle="-|>", color=color,
                                lw=1.8, mutation_scale=16),
                zorder=2)


def arc_place_to_trans(ax, px, py, tx, ty):
    """Arrow from edge of place to edge of transition bar."""
    # find point on circle edge toward (tx, ty)
    dx, dy = tx - px, ty - py
    dist = (dx**2 + dy**2) ** 0.5
    sx, sy = px + dx / dist * PLACE_R, py + dy / dist * PLACE_R
    # find point on transition edge toward (px, py)
    # clamp to bar rectangle
    ex = np.clip(tx + (-dx / dist) * TRANS_W * 1.5, tx - TRANS_W, tx + TRANS_W)
    ey = np.clip(ty + (-dy / dist) * TRANS_H * 1.5, ty - TRANS_H, ty + TRANS_H)
    arrow(ax, sx, sy, ex, ey)


def arc_trans_to_place(ax, tx, ty, px, py):
    dx, dy = px - tx, py - ty
    dist = (dx**2 + dy**2) ** 0.5
    sx = np.clip(tx + dx / dist * TRANS_W * 1.5, tx - TRANS_W, tx + TRANS_W)
    sy = np.clip(ty + dy / dist * TRANS_H * 1.5, ty - TRANS_H, ty + TRANS_H)
    ex, ey = px - dx / dist * PLACE_R, py - dy / dist * PLACE_R
    arrow(ax, sx, sy, ex, ey)


# ─────────────────────────────────────────────────────────────────────────────
# Diagram 1: simple linear net  p1 →[T1]→ p2 →[T2]→ p3
# token in p1 (before), then token in p2 (after T1 fires)
# ─────────────────────────────────────────────────────────────────────────────
fig, ax = setup(9, 2.8)
ax.set_xlim(-0.5, 8.5)
ax.set_ylim(-0.9, 1.1)

# Before state (left)
ax.text(1.5, 0.85, "Before", color=LABEL_COL, fontsize=12,
        ha="center", style="italic")
place(ax, 0.4, 0, tokens=1, label="p₁")
transition(ax, 1.5, 0, label="T₁", highlight=True)
place(ax, 2.6, 0, tokens=0, label="p₂")
transition(ax, 3.7, 0, label="T₂")
place(ax, 4.8, 0, tokens=0, label="p₃")
arc_place_to_trans(ax, 0.4, 0, 1.5, 0)
arc_trans_to_place(ax, 1.5, 0, 2.6, 0)
arc_place_to_trans(ax, 2.6, 0, 3.7, 0)
arc_trans_to_place(ax, 3.7, 0, 4.8, 0)

# Arrow between states
ax.annotate("T₁ fires", xy=(6.2, 0), xytext=(5.5, 0),
            arrowprops=dict(arrowstyle="-|>", color=FIRE_COL, lw=2, mutation_scale=18),
            color=FIRE_COL, fontsize=11, ha="left", va="center")

# After state (right)
place(ax, 6.2, 0, tokens=0, label="p₁")
transition(ax, 7.0, 0, label="T₁")
place(ax, 7.8, 0, tokens=1, label="p₂")
# (T2 and p3 not shown for brevity — clip)

fig.savefig(os.path.join(OUT, "linear_net.png"), dpi=150, bbox_inches="tight",
            facecolor=BG)
plt.close()


# ─────────────────────────────────────────────────────────────────────────────
# Diagram 2: AND-split / AND-join
# ─────────────────────────────────────────────────────────────────────────────
fig, ax = setup(10, 4.0)
ax.set_xlim(-0.5, 9.5)
ax.set_ylim(-1.8, 1.8)

# p_in → [A] → p_top, p_bot  (AND-split)
# p_top → [B] → p_mid_top
# p_bot → [C] → p_mid_bot
# p_mid_top, p_mid_bot → [D] → p_out  (AND-join)

px = [1.0, 2.2, 3.4, 3.4, 4.6, 4.6, 5.8, 7.0, 8.2]
# nodes: p_in(0), T_A(1), p_top(2), p_bot(3), T_B(4), T_C(5), p_mt(6), p_mb -- reuse positions below

# Use named coords
coords = {
    "p_in":    (0.5, 0.0),
    "T_A":     (1.8, 0.0),
    "p_top":   (3.1, 0.8),
    "p_bot":   (3.1,-0.8),
    "T_B":     (4.4, 0.8),
    "T_C":     (4.4,-0.8),
    "p_mt":    (5.7, 0.8),
    "p_mb":    (5.7,-0.8),
    "T_D":     (7.0, 0.0),
    "p_out":   (8.3, 0.0),
}

# Draw
for name, (x, y) in coords.items():
    if name.startswith("p_"):
        tok = 1 if name == "p_in" else 0
        place(ax, x, y, tokens=tok, label=name.replace("_", " "))
    else:
        transition(ax, x, y, label=name.replace("T_", ""))

# Arcs
arcs = [
    ("p_in","T_A"), ("T_A","p_top"), ("T_A","p_bot"),
    ("p_top","T_B"), ("T_B","p_mt"),
    ("p_bot","T_C"), ("T_C","p_mb"),
    ("p_mt","T_D"), ("p_mb","T_D"), ("T_D","p_out"),
]
for src, dst in arcs:
    sx, sy = coords[src]
    dx, dy = coords[dst]
    if src.startswith("p_"):
        arc_place_to_trans(ax, sx, sy, dx, dy)
    else:
        arc_trans_to_place(ax, sx, sy, dx, dy)

ax.text(1.8, -1.6, "AND-split", color=FIRE_COL, fontsize=11, ha="center", style="italic")
ax.text(7.0, -1.6, "AND-join", color=FIRE_COL, fontsize=11, ha="center", style="italic")

fig.savefig(os.path.join(OUT, "and_split_join.png"), dpi=150, bbox_inches="tight",
            facecolor=BG)
plt.close()


# ─────────────────────────────────────────────────────────────────────────────
# Diagram 3: XOR-split / XOR-join
# ─────────────────────────────────────────────────────────────────────────────
fig, ax = setup(10, 4.0)
ax.set_xlim(-0.5, 9.5)
ax.set_ylim(-1.8, 1.8)

coords2 = {
    "p_in":   (0.5, 0.0),
    "T_A":    (1.8, 0.0),
    "p_top":  (3.1, 0.8),
    "p_bot":  (3.1,-0.8),
    "T_B":    (4.4, 0.8),   # guard=true
    "T_C":    (4.4,-0.8),   # guard=false
    "p_mt":   (5.7, 0.8),
    "p_mb":   (5.7,-0.8),
    "T_D":    (7.0, 0.0),
    "p_out":  (8.3, 0.0),
}

for name, (x, y) in coords2.items():
    if name.startswith("p_"):
        tok = 1 if name == "p_in" else 0
        place(ax, x, y, tokens=tok, label=name.replace("_", " "))
    else:
        hi = name in ("T_B",)   # highlight the "true" branch
        transition(ax, x, y, highlight=hi)

# guard labels
ax.text(4.4, 1.4, "guard = true", color=FIRE_COL, fontsize=10, ha="center")
ax.text(4.4,-1.4, "guard = false", color=LABEL_COL, fontsize=10, ha="center")

arcs2 = [
    ("p_in","T_A"), ("T_A","p_top"), ("T_A","p_bot"),
    ("p_top","T_B"), ("T_B","p_mt"),
    ("p_bot","T_C"), ("T_C","p_mb"),
    ("p_mt","T_D"), ("p_mb","T_D"), ("T_D","p_out"),
]
for src, dst in arcs2:
    sx, sy = coords2[src]
    dx, dy = coords2[dst]
    if src.startswith("p_"):
        arc_place_to_trans(ax, sx, sy, dx, dy)
    else:
        arc_trans_to_place(ax, sx, sy, dx, dy)

ax.text(1.8, -1.6, "XOR-split", color=FIRE_COL, fontsize=11, ha="center", style="italic")
ax.text(7.0, -1.6, "XOR-join",  color=FIRE_COL, fontsize=11, ha="center", style="italic")

fig.savefig(os.path.join(OUT, "xor_split_join.png"), dpi=150, bbox_inches="tight",
            facecolor=BG)
plt.close()

print("Diagrams saved to", OUT)
