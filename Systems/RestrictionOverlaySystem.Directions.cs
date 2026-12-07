using Colossal.Mathematics;
using Game.Rendering;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace RouteFilter.Systems;

public sealed partial class RestrictionOverlaySystem
{
    private struct EntryStroke
    {
        public float3 Start, End;
        public bool Enabled, Supported;
    }

    private struct DrawEntryJob : IJob
    {
        public OverlayRenderSystem.Buffer Buffer;
        public FixedList4096Bytes<EntryStroke> Strokes;
        public void Execute()
        {
            foreach (var stroke in Strokes)
            {
                var active = stroke.Enabled && stroke.Supported;
                var color = active ? new Color(.18f, .82f, 1f, .95f) : new Color(.66f, .74f, .78f, .4f);
                Buffer.DrawLine(color, new Line3.Segment(stroke.Start, stroke.End), .8f, false);
                Buffer.DrawCircle(color, new Color(color.r, color.g, color.b, active ? .8f : .15f), .25f,
                    OverlayRenderSystem.StyleFlags.Projected | OverlayRenderSystem.StyleFlags.DepthFadeBelow,
                    new float2(0f, 1f), (stroke.Start + stroke.End) * .5f, 1.5f);
            }
        }
    }

    private void DrawEntryDirections()
    {
        var bars = m_Tool.EntryBars;
        if (bars.Count == 0) return;
        var buffer = m_Overlay.GetBuffer(out var dependencies);
        var job = new DrawEntryJob { Buffer = buffer };
        for (var i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            job.Strokes.Add(new EntryStroke { Start = bar.Start, End = bar.End,
                Enabled = bar.Enabled, Supported = m_Tool.EntryDirectionsSupported });
        }
        Dependency = job.Schedule(JobHandle.CombineDependencies(Dependency, dependencies));
        m_Overlay.AddBufferWriter(Dependency);
    }
}
