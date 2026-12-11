using System;
using HarmonyLib;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>The scene's custom reflection texture. Newer Unity versions deprecate RenderSettings.customReflection, whose getter
    /// throws when the texture is not a Cubemap; they have customReflectionTexture (a Texture) instead.
    /// KSP's own Unity (2019.4) has only customReflection.</summary>
    internal static class ReflectionTexture
    {
        private static readonly Func<Texture> get;
        private static readonly Action<Texture> set;

        static ReflectionTexture()
        {
            var p = typeof(RenderSettings).GetProperty("customReflectionTexture", AccessTools.all);
            var g = p?.GetGetMethod(true);
            var s = p?.GetSetMethod(true);
            if (p != null && p.PropertyType == typeof(Texture) && g != null && s != null)
            {
                get = (Func<Texture>)Delegate.CreateDelegate(typeof(Func<Texture>), g);
                set = (Action<Texture>)Delegate.CreateDelegate(typeof(Action<Texture>), s);
            }
            else
            {
                get = () => RenderSettings.customReflection;
                set = t => RenderSettings.customReflection = t as Cubemap;
            }
        }

        public static Texture Current { get => get(); set => set(value); }
    }
}
