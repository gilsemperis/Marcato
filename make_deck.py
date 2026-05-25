"""Generate Marcato intro deck as a .pptx file."""

from pptx import Presentation
from pptx.util import Inches, Pt, Emu
from pptx.dml.color import RGBColor
from pptx.enum.text import PP_ALIGN
from pptx.util import Inches, Pt
import copy

# ── palette ──────────────────────────────────────────────────────────────────
DARK_BG    = RGBColor(0x1E, 0x1E, 0x2E)   # near-black
ACCENT     = RGBColor(0x89, 0xB4, 0xFA)   # catppuccin blue
ACCENT2    = RGBColor(0xA6, 0xE3, 0xA1)   # catppuccin green
ACCENT3    = RGBColor(0xF3, 0x8B, 0xA8)   # catppuccin red
WHITE      = RGBColor(0xFF, 0xFF, 0xFF)
LIGHT_GRAY = RGBColor(0xCD, 0xD6, 0xF4)
DIM_GRAY   = RGBColor(0x58, 0x5B, 0x70)
CODE_BG    = RGBColor(0x31, 0x32, 0x44)

W = Inches(13.333)   # 16:9 width
H = Inches(7.5)      # 16:9 height

prs = Presentation()
prs.slide_width  = W
prs.slide_height = H

BLANK = prs.slide_layouts[6]   # completely blank


# ── helpers ──────────────────────────────────────────────────────────────────
def add_slide():
    slide = prs.slides.add_slide(BLANK)
    # solid dark background
    bg = slide.background.fill
    bg.solid()
    bg.fore_color.rgb = DARK_BG
    return slide


def txb(slide, text, x, y, w, h,
        size=24, bold=False, color=WHITE,
        align=PP_ALIGN.LEFT, wrap=True, italic=False):
    box = slide.shapes.add_textbox(x, y, w, h)
    box.word_wrap = wrap
    tf = box.text_frame
    tf.word_wrap = wrap
    p = tf.paragraphs[0]
    p.alignment = align
    run = p.add_run()
    run.text = text
    run.font.size = Pt(size)
    run.font.bold = bold
    run.font.italic = italic
    run.font.color.rgb = color
    return box


def heading(slide, text, y=Inches(0.35), size=36):
    txb(slide, text, Inches(0.6), y, Inches(12.1), Inches(0.7),
        size=size, bold=True, color=ACCENT, align=PP_ALIGN.LEFT)


def divider(slide, y):
    from pptx.util import Pt as UPt
    line = slide.shapes.add_connector(
        1,  # MSO_CONNECTOR_TYPE.STRAIGHT
        Inches(0.6), y, Inches(12.7), y
    )
    line.line.color.rgb = ACCENT
    line.line.width = Pt(1.5)


def bullet_box(slide, items, x, y, w, h, size=20, indent_items=None):
    """items = list of strings; indent_items = set of indices that are sub-bullets."""
    box = slide.shapes.add_textbox(x, y, w, h)
    box.word_wrap = True
    tf = box.text_frame
    tf.word_wrap = True
    indent_items = indent_items or set()
    for i, item in enumerate(items):
        p = tf.add_paragraph() if i > 0 else tf.paragraphs[0]
        p.alignment = PP_ALIGN.LEFT
        is_sub = i in indent_items
        p.level = 1 if is_sub else 0
        run = p.add_run()
        run.text = ("  ‣ " if is_sub else "• ") + item
        run.font.size = Pt(size - 2 if is_sub else size)
        run.font.color.rgb = LIGHT_GRAY if not is_sub else RGBColor(0xBA, 0xC2, 0xDE)
        run.font.bold = False
    return box


def code_box(slide, code, x, y, w, h, size=15):
    """Monospace code block on a dark rect."""
    rect = slide.shapes.add_shape(
        1,  # MSO_SHAPE_TYPE.RECTANGLE
        x, y, w, h
    )
    rect.fill.solid()
    rect.fill.fore_color.rgb = CODE_BG
    rect.line.color.rgb = DIM_GRAY
    rect.line.width = Pt(0.75)

    box = slide.shapes.add_textbox(x + Inches(0.15), y + Inches(0.12),
                                   w - Inches(0.3), h - Inches(0.24))
    box.word_wrap = False
    tf = box.text_frame
    tf.word_wrap = False
    lines = code.strip().split('\n')
    for i, line in enumerate(lines):
        p = tf.add_paragraph() if i > 0 else tf.paragraphs[0]
        run = p.add_run()
        run.text = line
        run.font.size = Pt(size)
        run.font.color.rgb = LIGHT_GRAY
        from pptx.util import Pt as UPt
        p.space_before = UPt(0)
        p.space_after  = UPt(0)
    return box


def label(slide, text, x, y, color=ACCENT2, size=14):
    txb(slide, text, x, y, Inches(2), Inches(0.35),
        size=size, bold=True, color=color)


# ══════════════════════════════════════════════════════════════════════════════
# Slide 1 — Petri Net Basics
# ══════════════════════════════════════════════════════════════════════════════
s = add_slide()
heading(s, "Petri Nets — Building Blocks")
divider(s, Inches(1.15))

# left column: concepts
bullet_box(s, [
    "Place  (circle) — holds tokens; represents a condition or state",
    "Transition  (bar) — represents an event or action",
    "Arc — directed edge from place→transition or transition→place",
    "Token  (filled dot) — a unit of data flowing through the net",
    "Marking — the current distribution of tokens across all places",
    "Enabling rule — a transition fires when every input place holds\n"
    "  enough tokens (≥ arc weight); firing consumes and produces tokens.",
], Inches(0.6), Inches(1.3), Inches(5.6), Inches(4.8), size=18)

# right: rendered diagram
s.shapes.add_picture(
    r"c:\Semperis\vibeworkflow\docs\diagrams\linear_net.png",
    Inches(6.5), Inches(1.3), Inches(6.5), Inches(2.6))

# bottom note
txb(s,
    "Petri nets give workflows a precise mathematical semantics — enabling formal proofs of correctness.",
    Inches(0.6), Inches(6.8), Inches(12.1), Inches(0.45),
    size=15, italic=True, color=DIM_GRAY)


# ══════════════════════════════════════════════════════════════════════════════
# Slide 2 — Petri Net Patterns
# ══════════════════════════════════════════════════════════════════════════════
s = add_slide()
heading(s, "Petri Net Patterns")
divider(s, Inches(1.15))

# AND-split / AND-join
txb(s, "AND-Split / AND-Join  (parallel branches)", Inches(0.6), Inches(1.25), Inches(12.1), Inches(0.4),
    size=20, bold=True, color=ACCENT)
s.shapes.add_picture(
    r"c:\Semperis\vibeworkflow\docs\diagrams\and_split_join.png",
    Inches(0.6), Inches(1.75), Inches(8.5), Inches(3.0))
txb(s,
    "The split transition fires → places a token on every output place simultaneously.\n"
    "The join transition fires only when all input places each hold a token.\n"
    "Models true concurrency: branches run in parallel.",
    Inches(9.25), Inches(2.1), Inches(3.9), Inches(2.5), size=16, color=LIGHT_GRAY)

# XOR-split / XOR-join
txb(s, "XOR-Split / XOR-Join  (conditional routing)", Inches(0.6), Inches(4.9), Inches(12.1), Inches(0.4),
    size=20, bold=True, color=ACCENT3)
s.shapes.add_picture(
    r"c:\Semperis\vibeworkflow\docs\diagrams\xor_split_join.png",
    Inches(0.6), Inches(5.4), Inches(8.5), Inches(1.85))
txb(s,
    "Guard conditions on output arcs ensure exactly one branch fires.\n"
    "Only one token is produced — the case follows exactly one path.",
    Inches(9.25), Inches(5.55), Inches(3.9), Inches(1.5), size=16, color=LIGHT_GRAY)


# ══════════════════════════════════════════════════════════════════════════════
# Slide 3 — Van der Aalst Workflow Nets
# ══════════════════════════════════════════════════════════════════════════════
s = add_slide()
heading(s, "Workflow Nets  (van der Aalst, 1994–1998)")
divider(s, Inches(1.15))

txb(s, "A Workflow Net is a Petri net with three structural guarantees:",
    Inches(0.6), Inches(1.3), Inches(12.1), Inches(0.45),
    size=20, color=LIGHT_GRAY)

props = [
    ("Single source / sink",
     "One dedicated start place (i) with no incoming arcs; one end place (o) with no outgoing arcs.\n"
     "A case (workflow instance) begins with a token in i and completes when a token reaches o."),
    ("Strong connectivity",
     "Every node (place or transition) lies on at least one directed path from i to o.\n"
     "Dead nodes — unreachable or unable to contribute to completion — are forbidden."),
    ("Soundness",
     "Three provable properties:\n"
     "  1. Option to complete  — from any reachable marking, o is reachable.\n"
     "  2. Proper completion   — when o holds a token, all other places are empty.\n"
     "  3. No dead transitions — every transition can fire in at least one execution."),
    ("Maximal concurrent step",
     "All enabled transitions fire atomically in one step (not one-at-a-time).\n"
     "Gives AND-split / AND-join semantics without extra synchronization logic."),
]

y = Inches(1.9)
for title, body in props:
    txb(s, title, Inches(0.6), y, Inches(3.5), Inches(0.4),
        size=18, bold=True, color=ACCENT)
    txb(s, body, Inches(4.2), y, Inches(8.5), Inches(0.95),
        size=16, color=LIGHT_GRAY)
    y += Inches(1.15)

txb(s,
    'W.M.P. van der Aalst — "Modelling and analysing workflow using a Petri-net based approach" (1994)  ·  '
    '"The Application of Petri Nets to Workflow Management" (1998)',
    Inches(0.6), Inches(6.8), Inches(12.1), Inches(0.45),
    size=13, italic=True, color=DIM_GRAY)


# ══════════════════════════════════════════════════════════════════════════════
# Slide 4 — Marcato Architecture
# ══════════════════════════════════════════════════════════════════════════════
s = add_slide()
heading(s, "Marcato — Architecture")
divider(s, Inches(1.15))

# Two-layer description
txb(s, "Two-layer design: formal core + workflow API",
    Inches(0.6), Inches(1.3), Inches(12.1), Inches(0.4),
    size=20, color=LIGHT_GRAY)

# Layer boxes
def layer_box(slide, title, bullets, x, y, w, h, accent):
    rect = slide.shapes.add_shape(1, x, y, w, h)
    rect.fill.solid()
    rect.fill.fore_color.rgb = CODE_BG
    rect.line.color.rgb = accent
    rect.line.width = Pt(2)
    txb(slide, title, x + Inches(0.15), y + Inches(0.12), w - Inches(0.3), Inches(0.45),
        size=18, bold=True, color=accent)
    bullet_box(slide, bullets,
               x + Inches(0.15), y + Inches(0.6), w - Inches(0.3), h - Inches(0.75),
               size=16)

layer_box(s, "Marcato.WorkflowNet  (public API)",
    [
        "Activity — stateless business logic unit (Execute + Compensate)",
        "ActivityWorkflowBuilder — fluent DSL: .Activity(), .Fork(), .Decision(), .RecoveryPoint()",
        "WorkflowEngine — execution, event sourcing, snapshot, recovery",
        "WorkflowInstance — runtime state (marking + variables + status)",
        "WorkflowEvents — append-only audit log of every lifecycle event",
    ],
    Inches(0.5), Inches(1.85), Inches(12.3), Inches(2.35), ACCENT)

layer_box(s, "Marcato.PetriNet  (implementation detail)",
    [
        "Place / Transition / Arc — immutable shared topology",
        "Marking — all per-instance mutable token state; thread-safe",
        "Arc kinds: NormalArc (weight + guard), ResetArc, ReadArc, InhibitorArc",
        "Enabling / firing: maximal concurrent step via Task.WhenAll",
    ],
    Inches(0.5), Inches(4.35), Inches(12.3), Inches(2.0), ACCENT2)

txb(s, "The Petri net layer is an implementation detail — library consumers only touch WorkflowNet.",
    Inches(0.6), Inches(6.55), Inches(12.1), Inches(0.45),
    size=15, italic=True, color=DIM_GRAY)


# ══════════════════════════════════════════════════════════════════════════════
# Slide 5 — Failure Handling
# ══════════════════════════════════════════════════════════════════════════════
s = add_slide()
heading(s, "Failure Handling")
divider(s, Inches(1.15))

cols = [
    ("Compensation  (backward undo)",
     ACCENT3,
     [
         "Override Activity.Compensate() on any step with external side effects.",
         "On unhandled failure the engine scans the event log in reverse and invokes each compensator with the exact output data that activity originally produced.",
         "Terminal statuses: Compensated, CompensationFailed, Failed.",
     ],
     'public override async Task Compensate(\n'
     '    IActivityContext ctx,\n'
     '    IToken ownOutput,\n'
     '    WorkflowError cause)\n'
     '{\n'
     '    await RefundAsync(\n'
     '        ownOutput.Data["chargeId"]);\n'
     '}'),
    ("RecoveryPoint  (retry scope)",
     ACCENT,
     [
         "Wraps a SESE region with an entry-point snapshot.",
         "On failure: compensates back to snapshot, restores marking, retries per policy.",
         "Policies: EscalateImmediately, Retry(n), FixedDelay, ExponentialBackoff.",
         "Scopes are nestable; escalation propagates outward.",
     ],
     '.RecoveryPoint("charge-scope",\n'
     '    scope => scope\n'
     '        .Activity(new ReserveInventory())\n'
     '        .Activity(new ChargeCard()),\n'
     '    RecoveryPolicy.ExponentialBackoff(\n'
     '        maxAttempts: 3,\n'
     '        baseDelay: TimeSpan.FromSeconds(1)))'),
    ("Reset Arcs  (forward cancel)",
     ACCENT2,
     [
         "Drain in-flight tokens from a region and route forward to an alternate path.",
         "Use for timeouts, races, external cancellation signals.",
         "Never gate transition enabling — correct-by-construction.",
     ],
     '// timeout arc drains\n'
     '// pending-approval branch\n'
     '// and routes to "declined"\n'
     '//\n'
     '// configured at the net level\n'
     '// via the builder API'),
]

col_w = Inches(4.1)
for i, (title, color, bullets, code) in enumerate(cols):
    x = Inches(0.3) + i * (col_w + Inches(0.15))
    txb(s, title, x, Inches(1.3), col_w, Inches(0.45),
        size=16, bold=True, color=color)
    bullet_box(s, bullets, x, Inches(1.8), col_w, Inches(2.3), size=14)
    code_box(s, code, x, Inches(4.2), col_w, Inches(2.85), size=12)


# ══════════════════════════════════════════════════════════════════════════════
# Slide 6 — How to Use It
# ══════════════════════════════════════════════════════════════════════════════
s = add_slide()
heading(s, "How to Use Marcato")
divider(s, Inches(1.15))

steps = ["1  Define activities", "2  Build the workflow", "3  Execute"]
xs = [Inches(0.5), Inches(4.55), Inches(9.0)]
ws = [Inches(3.85), Inches(4.3), Inches(4.15)]

codes = [
'''\
public class ChargeCardActivity : Activity
{
    public override async Task<TokenData>
        Execute(IActivityContext ctx,
                IToken incoming)
    {
        var id = await ChargeAsync(
            incoming.Data["orderId"]);
        var result = CopyData(incoming);
        result.SetValue("chargeId", id);
        return result;
    }

    public override async Task
        Compensate(IActivityContext ctx,
                   IToken ownOutput,
                   WorkflowError cause)
    {
        await RefundAsync(
            ownOutput.Data["chargeId"]);
    }
}''',

'''\
var workflow =
  new ActivityWorkflowBuilder(
          "order-workflow")
    .Activity(new ValidateOrder())
    .Decision("valid?", d => d
        .Then(
          ctx => (bool)ctx["isValid"],
          ok => ok
            .Activity(new ChargeCard())
            .Activity(new ShipOrder()))
        .Else(no => no
            .Activity(new Reject())))
    .Build();''',

'''\
var engine = new WorkflowEngine(
    eventStore:
        new InMemoryWorkflowEventStore(),
    snapshotStore:
        new InMemorySnapshotStore(),
    snapshotPolicy:
        new EveryNStepsSnapshotPolicy(10));

var instance = engine.CreateInstance(
    workflow,
    initialData: new Dictionary<string,
        object> { ["orderId"] = "ORD-1" });

await engine.ExecuteToCompletion(
    instance);

// instance.Status =>
//   Completed | Failed | Compensated''',
]

for title, x, w, code in zip(steps, xs, ws, codes):
    txb(s, title, x, Inches(1.3), w, Inches(0.4),
        size=17, bold=True, color=ACCENT)
    code_box(s, code, x, Inches(1.75), w, Inches(5.35), size=12)


# ── save ──────────────────────────────────────────────────────────────────────
out = r"c:\Semperis\vibeworkflow\Marcato-Intro.pptx"
prs.save(out)
print(f"Saved: {out}")
