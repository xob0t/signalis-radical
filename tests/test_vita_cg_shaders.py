"""PS Vita Cg shader compilation and reflection tests for playtest root fixes."""

import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
CG = ROOT / "recovered/cg"


def _gxp_parameters(blob: bytes):
    assert blob[:4] == b"GXP\0", "not a valid GXP binary"
    count, relative = struct.unpack_from("<II", blob, 36)
    for i in range(count):
        offset = 40 + relative + 16 * i
        delta, kind, layout, semantic, index, size, resource = struct.unpack_from("<i4BII", blob, offset)
        name = blob[offset + delta:].split(b"\0", 1)[0]
        yield name, kind, layout, semantic, index, size, resource


def _compile_cg(compiler: str, shader_name: str, flags: str, tmp: Path):
    profile = "sce_vp_psp2" if ".vert." in shader_name else "sce_fp_psp2"
    out = tmp / "out.gxp"
    args = [compiler, "-W1", "-profile", profile]
    for flag in flags.split():
        args.append("-D" + flag)
    args.extend(["-o", str(out), str(CG / shader_name)])
    res = subprocess.run(args, capture_output=True, text=True)
    return res, out.read_bytes() if res.returncode == 0 and out.is_file() else b""


class VitaCgShaderFixesTests(unittest.TestCase):
    def _compiler(self):
        return os.environ.get("RADICAL_PSP2CGC") or shutil.which("psp2cgc")

    def _assert_compiles(self, compiler, shader_name, flags, tmp):
        res, blob = _compile_cg(compiler, shader_name, flags, tmp)
        self.assertEqual(res.returncode, 0, f"{shader_name} [{flags}]: {res.stdout}{res.stderr}")
        self.assertNotRegex(res.stdout + res.stderr, r"(?i)\bwarning\b|D5202", f"{shader_name} [{flags}]")
        params = list(_gxp_parameters(blob))
        samplers = {p for p, kind, *_ in params if kind & 15 == 2}
        uniforms = {p for p, kind, *_ in params if kind & 15 == 1}
        return samplers, uniforms

    def test_stylized_water_transparency_wiring(self):
        for name in ("stylized-water.frag.cg", "stylized-water-add.frag.cg"):
            src = (CG / name).read_text(encoding="utf-8")
            self.assertIn("#ifdef HAS__Transparency", src, name)
            self.assertIn("uniform float _Transparency;", src, name)
            self.assertIn("saturate((half)_Transparency)", src, name)
            self.assertIn("(wc.a > half(0.001)) ? wc.a : half(0.85)", src, name)

        compiler = self._compiler()
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as td:
            tmp = Path(td)
            _, u = self._assert_compiles(
                compiler, "stylized-water.frag.cg",
                "DIRECTIONAL HAS__WaterColor HAS__WaterShallowColor HAS__Transparency HAS__LightColor0 HAS__WorldSpaceLightPos0",
                tmp,
            )
            self.assertIn(b"_Transparency", u)

            _, u_no_t = self._assert_compiles(
                compiler, "stylized-water.frag.cg",
                "DIRECTIONAL HAS__WaterColor HAS__WaterShallowColor HAS__LightColor0 HAS__WorldSpaceLightPos0",
                tmp,
            )
            self.assertNotIn(b"_Transparency", u_no_t)

            _, u_add = self._assert_compiles(
                compiler, "stylized-water-add.frag.cg",
                "SPOT HAS__WaterColor HAS__WaterShallowColor HAS__Transparency HAS__LightColor0",
                tmp,
            )
            self.assertIn(b"_Transparency", u_add)

    def test_sprites_diffuse_premultiplied_lit_passes(self):
        rows = [line.split("\t") for line in (CG / "cg-programs.txt").read_text(encoding="utf-8").splitlines()
                if line.startswith("program\t")]
        by_key = {(r[1], r[2]): r[3:] for r in rows}
        self.assertEqual(by_key["Sprites/Diffuse", "0"], ["-", "forward-lit.vert.cg", "sprites-diffuse.frag.cg"])
        self.assertEqual(by_key["Sprites/Diffuse", "1"], ["-", "forward-add.vert.cg", "sprites-diffuse-add.frag.cg"])

        base_src = (CG / "sprites-diffuse.frag.cg").read_text(encoding="utf-8")
        add_src = (CG / "sprites-diffuse-add.frag.cg").read_text(encoding="utf-8")
        self.assertIn("return half4(saturate(rgb) * c.a, c.a);", base_src)
        self.assertIn("ndl * atten * fog * c.a", add_src)
        for vs_name in ("forward-lit.vert.cg", "forward-add.vert.cg"):
            vs_src = (CG / vs_name).read_text(encoding="utf-8")
            self.assertIn("if (dot(normal, normal) < 1e-6) normal = float3(0.0, 0.0, -1.0);", vs_src, vs_name)
            self.assertIn("HAS__Flip", vs_src, vs_name)
            self.assertIn("HAS__RendererColor", vs_src, vs_name)

        compiler = self._compiler()
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as td:
            tmp = Path(td)
            for flags in (
                "DIRECTIONAL LIGHTPROBE_SH ETC1_EXTERNAL_ALPHA HAS__EnableExternalAlpha HAS__LightColor0 HAS__WorldSpaceLightPos0",
                "DIRECTIONAL FOG_LINEAR HAS__Color HAS__LightColor0 HAS__WorldSpaceLightPos0 HAS_unity_FogColor HAS_unity_FogParams",
                "DIRECTIONAL HAS__LightColor0",
            ):
                s, u = self._assert_compiles(compiler, "sprites-diffuse.frag.cg", flags, tmp)
                self.assertIn(b"_MainTex", s)
                self.assertEqual(b"_AlphaTex" in s, "ETC1_EXTERNAL_ALPHA" in flags)
                self.assertEqual(b"_Color" in u, "HAS__Color" in flags)

            for flags in (
                "SPOT ETC1_EXTERNAL_ALPHA HAS__EnableExternalAlpha HAS__LightColor0",
                "POINT FOG_LINEAR HAS__LightColor0 HAS_unity_FogParams",
                "DIRECTIONAL_COOKIE HAS__LightColor0",
                "DIRECTIONAL HAS__LightColor0",
            ):
                s, _ = self._assert_compiles(compiler, "sprites-diffuse-add.frag.cg", flags, tmp)
                self.assertIn(b"_MainTex", s)
                self.assertEqual(b"_LightTexture0" in s, ("SPOT" in flags or "DIRECTIONAL_COOKIE" in flags))

            for vs in ("forward-lit.vert.cg", "forward-add.vert.cg"):
                _, u = self._assert_compiles(
                    compiler, vs,
                    "RADICAL_RIGID_VS HAS_unity_MatrixVP HAS_unity_WorldToObject HAS__Color HAS__RendererColor HAS__Flip",
                    tmp,
                )
                self.assertTrue({b"_Color", b"_RendererColor", b"_Flip"}.issubset(u), vs)

            # forward-lit.vert.cg must accumulate VERTEXLIGHT_ON 4-point lights into o_sh.
            _, u_vl = self._assert_compiles(
                compiler, "forward-lit.vert.cg",
                "RADICAL_RIGID_VS DIRECTIONAL LIGHTPROBE_SH VERTEXLIGHT_ON "
                "HAS_unity_MatrixVP HAS_unity_WorldToObject HAS__Color HAS__RendererColor HAS__Flip "
                "HAS_unity_4LightPosX0 HAS_unity_4LightPosY0 HAS_unity_4LightPosZ0 "
                "HAS_unity_4LightAtten0 HAS_unity_LightColor",
                tmp,
            )
            self.assertTrue(
                {b"unity_4LightPosX0", b"unity_4LightPosY0", b"unity_4LightPosZ0",
                 b"unity_4LightAtten0", b"unity_LightColor"}.issubset(u_vl)
            )

    def test_interaction_indicator_orange_and_vhs_feedback_color(self):
        glitch_src = (CG / "sprites-glitch.frag.cg").read_text(encoding="utf-8")
        self.assertIn("half3(1.0, 0.52, 0.08)", glitch_src)
        self.assertIn("abs(_ColorIntensity - 0.10) < 0.02", glitch_src)
        self.assertIn("abs(_DispProbability - 0.08) < 0.02", glitch_src)

        vhs_src = (CG / "post-vhs-third.frag.cg").read_text(encoding="utf-8")
        self.assertIn("#ifdef HAS_feedbackColor", vhs_src)
        self.assertIn("uniform float4 feedbackColor;", vhs_src)
        self.assertIn("fb.rgb * (half3)feedbackColor.rgb", vhs_src)

        compiler = self._compiler()
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as td:
            tmp = Path(td)
            _, u = self._assert_compiles(
                compiler, "sprites-glitch.frag.cg",
                "PIXELSNAP_ON HAS__GlitchInterval HAS__DispIntensity HAS__DispProbability "
                "HAS__ColorIntensity HAS__ColorProbability HAS__DispGlitchOn HAS__ColorGlitchOn HAS__Time",
                tmp,
            )
            self.assertTrue({b"_ColorGlitchOn", b"_ColorIntensity", b"_DispProbability"}.issubset(u))
            # Unlit/Transparent Modded compiles without glitch uniforms.
            _, u_unlit = self._assert_compiles(compiler, "sprites-glitch.frag.cg", "", tmp)
            self.assertNotIn(b"_ColorGlitchOn", u_unlit)

            _, u_vhs = self._assert_compiles(
                compiler, "post-vhs-third.frag.cg",
                "HAS_feedbackAmount HAS_feedbackColor",
                tmp,
            )
            self.assertTrue({b"feedbackAmount", b"feedbackColor"}.issubset(u_vhs))

    def test_forward_add_spot_shadow_sampling(self):
        vs_src = (CG / "forward-add.vert.cg").read_text(encoding="utf-8")
        fs_src = (CG / "forward-add.frag.cg").read_text(encoding="utf-8")
        self.assertIn("uniform float4 unity_WorldToShadow[4];", vs_src)
        self.assertIn("out float4 o_shadow : TEXCOORD6,", vs_src)
        self.assertIn("uniform sampler2D _ShadowMapTexture;", fs_src)
        self.assertIn("uniform float4 _LightShadowData;", fs_src)
        self.assertIn("f1tex2D(_ShadowMapTexture, saturate(shadow_uv.xy))", fs_src)
        self.assertIn("lerp((half)_LightShadowData.x, half(1.0), unshadowed)", fs_src)

        compiler = self._compiler()
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as td:
            tmp = Path(td)
            for rigid in ("", "RADICAL_RIGID_VS "):
                _, u = self._assert_compiles(
                    compiler, "forward-add.vert.cg",
                    rigid + "SPOT SHADOWS_DEPTH HAS_unity_MatrixVP HAS_unity_WorldToLight",
                    tmp,
                )
                self.assertIn(b"unity_WorldToShadow", u)

            for extra in (
                "",
                "_ALPHATEST_ON HAS__Cutoff",
                "FOG_LINEAR HAS_unity_FogParams",
                "HAS__SidesScale HAS__TopScale HAS__YScale HAS__Tint HAS_unity_WorldToObject",
            ):
                s, u = self._assert_compiles(
                    compiler, "forward-add.frag.cg",
                    f"SPOT SHADOWS_DEPTH HAS__LightShadowData HAS__LightColor0 HAS__Color {extra}".strip(),
                    tmp,
                )
                self.assertIn(b"_ShadowMapTexture", s)
                self.assertIn(b"_LightTexture0", s)
                self.assertIn(b"_LightShadowData", u)

            # Without HAS__LightShadowData (e.g. EnemyShader_Ampli), _ShadowMapTexture is omitted.
            s_no, u_no = self._assert_compiles(
                compiler, "forward-add.frag.cg",
                "SPOT SHADOWS_DEPTH HAS__LightColor0",
                tmp,
            )
            self.assertNotIn(b"_ShadowMapTexture", s_no)
            self.assertNotIn(b"_LightShadowData", u_no)

    def test_orthographic_linear_fog_vertex_depth(self):
        for vs_name in ("standard-fwd.vert.cg", "forward-add.vert.cg", "forward-lit.vert.cg", "toon-fwd.vert.cg"):
            src = (CG / vs_name).read_text(encoding="utf-8")
            self.assertIn("dot(vp_r3, vp_r3) < 1e-6", src, vs_name)
            self.assertIn("(1.0 - c.z) * rsqrt(max(dot(vp_r2, vp_r2), 1e-12))", src, vs_name)

        compiler = self._compiler()
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as td:
            tmp = Path(td)
            for vs_name in ("standard-fwd.vert.cg", "forward-add.vert.cg", "forward-lit.vert.cg", "toon-fwd.vert.cg"):
                # Typical Standard/Toon FOG_LINEAR variant: NO _ProjectionParams or unity_OrthoParams in reflection.
                _, u_plain = self._assert_compiles(
                    compiler, vs_name,
                    "RADICAL_RIGID_VS FOG_LINEAR HAS_unity_MatrixVP HAS_unity_FogParams",
                    tmp,
                )
                self.assertNotIn(b"_ProjectionParams", u_plain, vs_name)
                self.assertNotIn(b"unity_OrthoParams", u_plain, vs_name)

                # Variant with HAS__ProjectionParams: uses _ProjectionParams.y near offset cleanly.
                _, u_proj = self._assert_compiles(
                    compiler, vs_name,
                    "RADICAL_RIGID_VS FOG_LINEAR HAS_unity_MatrixVP HAS_unity_FogParams HAS__ProjectionParams",
                    tmp,
                )
                self.assertIn(b"_ProjectionParams", u_proj, vs_name)

                # glstate_matrix_mvp fallback with HAS_unity_OrthoParams + HAS__ProjectionParams.
                _, u_mvp = self._assert_compiles(
                    compiler, vs_name,
                    "RADICAL_RIGID_VS FOG_LINEAR HAS_glstate_matrix_mvp HAS_unity_FogParams "
                    "HAS_unity_OrthoParams HAS__ProjectionParams",
                    tmp,
                )
                self.assertTrue({b"unity_OrthoParams", b"_ProjectionParams"}.issubset(u_mvp), vs_name)

    def test_mirror_surface_glass_fallback_and_blizzard_cleanup(self):
        mirror_src = (CG / "mirror-surface.frag.cg").read_text(encoding="utf-8")
        self.assertIn("half refl_luma = dot(refl, half3(0.299, 0.587, 0.114));", mirror_src)
        self.assertIn("lerp(spec, max(spec, glass_sheen), fallback)", mirror_src)

        bliz_src = (CG / "post-blizzard.frag.cg").read_text(encoding="utf-8")
        self.assertIn("if (_MidGrey.x != -1.0)", bliz_src)
        self.assertNotIn("half(0.045)", bliz_src)
        self.assertNotIn("half(0.56) * shadows", bliz_src)

        compiler = self._compiler()
        if not compiler:
            return
        work = ROOT / "work"
        work.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=work) as td:
            tmp = Path(td)
            s, u = self._assert_compiles(
                compiler, "mirror-surface.frag.cg",
                "DIRECTIONAL FOG_LINEAR HAS__Color HAS__ReflectionColor HAS__SpecColor "
                "HAS__Transparency HAS__WorldSpaceCameraPos HAS__WorldSpaceLightPos0 "
                "HAS__LightColor0 HAS_unity_FogColor HAS_unity_FogParams",
                tmp,
            )
            self.assertEqual(s, {b"_MainTex", b"_DetailTex"})
            self.assertTrue({b"_Color", b"_ReflectionColor", b"_SpecColor", b"_Transparency", b"unity_FogColor", b"unity_FogParams"}.issubset(u))

            s_b, u_b = self._assert_compiles(compiler, "post-blizzard.frag.cg", "", tmp)
            self.assertEqual(s_b, {b"_MainTex", b"_NoiseTex"})
            self.assertTrue({b"_NoiseAmount", b"_MidGrey", b"_NoisePerChannel"}.issubset(u_b))


if __name__ == "__main__":
    unittest.main()
