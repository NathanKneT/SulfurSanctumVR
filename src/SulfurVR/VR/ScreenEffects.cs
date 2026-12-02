using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using UnityEngine;

namespace SulfurVR.VR
{
    // The game's full-screen effects (hit, low health, wet, oily, frozen, burning, poison, shock, charm, flash) are
    // blits made for a flat screen: in the headset they covered part of each eye with a flat black and bloody layer
    // (fourth headset test). In VR they are all off, and so are the player's hit and low-health post-processing volumes;
    // ViewOverlays draws the hit and low health at the edges of the view instead, in the world, with a buzz.
    // The "Screen effects" setting picks how much of that: Full (hit flash and low-health pulse), Reduced (low-health
    // pulse only, dimmer), Off.
    [DefaultExecutionOrder(10030)]
    internal sealed class ScreenEffects : MonoBehaviour
    {
        private readonly HashSet<FullscreenEffects.EffectBase> mutedByUs = new HashSet<FullscreenEffects.EffectBase>();

        private void LateUpdate()
        {
            var fx = FullscreenEffects.instance;
            bool vr = XRBoot.Active;
            if (fx != null)
                foreach (var e in new[] { fx.hurtEffect, fx.lowHealthEffect, fx.deathEffect, fx.wetEffect, fx.oilyEffect, fx.frozenEffect,
                                          fx.burningEffect, fx.poisonEffect, fx.electrocutedEffect, fx.charmedEffect, fx.soulHurtEffect, fx.overlayColorEffect })
                    Set(e, vr);
            if (!vr) return;
            Player p = StaticInstance<GameManager>.Instance?.PlayerScript;
            if (p != null)
            {
                if (p.hurtEffect != null) p.hurtEffect.weight = 0f;
                if (p.lowHealthVignetteEffect != null) p.lowHealthVignetteEffect.weight = 0f;
            }
        }

        private void Set(FullscreenEffects.EffectBase e, bool mute)
        {
            if (e == null) return;
            if (mute) { e.mute = true; mutedByUs.Add(e); }
            else if (mutedByUs.Remove(e)) e.mute = false; // the game sets the wet one again itself when needed
        }
    }
}
