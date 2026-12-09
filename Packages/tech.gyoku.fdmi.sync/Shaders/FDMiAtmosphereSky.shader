// GPU Gems 2, Chapter 16 (Sean O'Neil), "Accurate Atmospheric Scattering".
// Single-scattering sky using the chapter's scale() fit for the optical-depth
// integral, with the full ray-marched in-scattering loop in the fragment stage.
//
// Unity adaptation:
// - The sky is evaluated in the FDMi Fixed Earth Frame (FEF), not in the moving
//   view frame. FDMiSkyboxDriver supplies the camera's absolute position (Earth
//   centre origin, metres) and the current root's absolute rotation. The driver
//   keeps the sky Earth-fixed while the view origin is rebased, so neither a
//   rebase nor head rotation moves the sky.
// - The sun direction follows Unity's standard skybox contract: the main
//   Directional Light via _WorldSpaceLightPos0. The direction is rotated from
//   the Unity view frame into FEF with the same root rotation.
// - Properties keep the Skybox/Procedural names and ranges (_SunDisk, _SunSize,
//   _SunSizeConvergence, _AtmosphereThickness, _SkyTint, _GroundColor,
//   _Exposure) so an existing procedural-sky material can be ported directly.
// - Ground fog: when RenderSettings fog is enabled, the planet/ground tint is
//   blended to the fog colour evaluated at the camera far clip. This is done
//   entirely with Unity's fog keywords/globals (multi_compile_fog), so no C#
//   side is required and the sky itself is not fogged.
//
// Runtime units are normalised by the planet radius. This keeps the ray/sphere
// arithmetic near 1.0 and avoids the ~0.5 m absolute-float cancellation that a
// 6.4e6 metre-space shader would have near the ground.
Shader "FDMi/Skybox/AtmosphericScattering"
{
    Properties
    {
        [KeywordEnum(None, Simple, High Quality)] _SunDisk ("Sun", Int) = 2
        _SunSize ("Sun Size", Range(0,1)) = 0.04
        _SunSizeConvergence ("Sun Size Convergence", Range(1,10)) = 5

        _AtmosphereThickness ("Atmosphere Thickness", Range(0,5)) = 1.0
        _SkyTint ("Sky Tint", Color) = (0.5, 0.5, 0.5, 1)
        _GroundColor ("Ground", Color) = (0.369, 0.349, 0.341, 1)
        _Exposure ("Exposure", Range(0, 8)) = 2.0

        [Header(FDMi sync)]
        // FDMiEarth.R_EARTH_M; FDMiSkyboxDriver writes it from the sync package.
        _PlanetRadius ("Planet Radius (m)", Float) = 6371000
        _Steps ("Scattering Steps", Range(2,16)) = 8
        _MieG ("Mie Phase G", Range(-0.999, 0.999)) = -0.99
        _RayleighPhaseAmount ("Rayleigh Phase Amount", Range(0,1)) = 0
        _GroundAmbient ("Ground Ambient", Range(0,1)) = 0.1
        _SunDiskIntensity ("Sun Disk Intensity", Float) = 8

        [HideInInspector] _SunDirection ("Sun Direction (view frame fallback)", Vector) = (0, 1, 0, 0)
        // Quaternion (x,y,z,w) mapping Unity view directions to FEF directions.
        [HideInInspector] _FDMiOriginRot ("FDMi Origin Rotation", Vector) = (0, 0, 0, 1)
        // Camera position from the Earth centre in metres, FEF axes.
         _FDMiCameraAbs ("FDMi Camera Absolute (m)", Vector) = (-3811539, 3641564, 3577908, 0)
    }

    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" }
        Cull Off ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            #pragma multi_compile_local _SUNDISK_NONE _SUNDISK_SIMPLE _SUNDISK_HIGH_QUALITY
            #pragma multi_compile_fog

            #include "UnityCG.cginc"
            #include "Lighting.cginc"

            uniform float _Exposure;
            uniform float _AtmosphereThickness;
            uniform float _SunSize;
            uniform float _SunSizeConvergence;
            uniform float4 _SkyTint;
            uniform float4 _GroundColor;

            uniform float _PlanetRadius;
            uniform float _Steps;
            uniform float _MieG;
            uniform float _RayleighPhaseAmount;
            uniform float _GroundAmbient;
            uniform float _SunDiskIntensity;

            uniform float4 _SunDirection;
            uniform float4 _FDMiOriginRot;
            uniform float4 _FDMiCameraAbs;

            #define PI 3.14159265358979

            // Normalised geometry: 1.0 is the planet surface, 1.025 the top of
            // the atmosphere (2.5% of the radius, matching the chapter demo).
            // scale() was fitted for this ratio and kScaleDepth = 0.25.
            static const float kInnerRadius = 1.0;
            static const float kOuterRadius = 1.025;
            static const float kScaleDepth = 0.25;
            static const float kScale = 1.0 / (kOuterRadius - kInnerRadius);
            static const float kScaleOverScaleDepth = kScale / kScaleDepth;
            static const float kMaxScatter = 50.0;

            static const float kSunBrightness = 20.0;
            static const float kMie = 0.0010;

            // Wavelengths in micrometres, as in the chapter / Unity procedural skybox.
            static const float3 kDefaultScatteringWavelength = float3(0.650, 0.570, 0.475);
            static const float3 kVariableRangeForScatteringWavelength = float3(0.15, 0.15, 0.15);

            #if defined(UNITY_COLORSPACE_GAMMA)
                #define GAMMA 2
                #define COLOR_2_GAMMA(color) color
                #define COLOR_2_LINEAR(color) color * color
                #define LINEAR_2_OUTPUT(color) sqrt(color)
            #else
                #define GAMMA 2.2
                #define COLOR_2_GAMMA(color) ((unity_ColorSpaceDouble.r > 2.0) ? pow(color, 1.0 / GAMMA) : color)
                #define COLOR_2_LINEAR(color) color
                #define LINEAR_2_OUTPUT(color) color
            #endif

            struct appdata_t
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 rayDirAbs : TEXCOORD0;
                float3 sunDirAbs : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // Quaternion * vector. q is (x,y,z,w).
            float3 RotateByQuat(float4 q, float3 v)
            {
                return v + 2.0 * cross(q.xyz, cross(q.xyz, v) + q.w * v);
            }

            // Optical-depth approximation from the chapter. The fit assumes the
            // 2.5% atmosphere / 0.25 scale-depth ratio above.
            float ScaleDepth(float inCos)
            {
                float x = 1.0 - inCos;
                return 0.25 * exp(-0.00287 + x * (0.459 + x * (3.83 + x * (-6.80 + x * 5.25))));
            }

            // Nearest and farthest intersections of a ray with a sphere.
            // pos is relative to the sphere centre; dir is normalised.
            float2 RaySphere(float3 pos, float3 dir, float radius)
            {
                float b = dot(pos, dir);
                float c = dot(pos, pos) - radius * radius;
                float d = b * b - c;
                if (d <= 0.0)
                    return float2(-1.0, -1.0);
                d = sqrt(d);
                return float2(-b - d, -b + d);
            }

            // Chapter Mie phase. eyeCos is the angle between the light direction
            // and the direction from the scattering point back to the eye.
            float GetMiePhase(float eyeCos, float eyeCos2, float g)
            {
                float g2 = g * g;
                float denom = max(1.0 + g2 - 2.0 * g * eyeCos, 1.0e-4);
                return 1.5 * ((1.0 - g2) / (2.0 + g2)) * (1.0 + eyeCos2) / pow(denom, 1.5);
            }

            // Sun disc. _SunSize follows Unity's 0..1 control but is mapped to a
            // physical angular radius: 0.04 -> 0.266 degrees (the real sun).
            // _SunSizeConvergence softens the limb; High Quality adds limb
            // darkening. _SunDiskIntensity is HDR and is tone-mapped by _Exposure.
            float GetSunDisc(float3 sunDir, float3 ray)
            {
                #if defined(_SUNDISK_NONE)
                    return 0.0;
                #else
                    if (_SunSize <= 1.0e-4)
                        return 0.0;

                    float angularRadius = _SunSize * 0.11625;
                    float cosR = cos(angularRadius);
                    float softness = max(
                        (1.0 - cosR) * 0.5 / max(_SunSizeConvergence, 1.0),
                        1.0e-7);
                    float cosA = dot(sunDir, ray);
                    float disc = smoothstep(cosR - softness, cosR, cosA);

                    #if defined(_SUNDISK_SIMPLE)
                        return disc;
                    #else
                        float mu = saturate((cosA - cosR) / max(1.0 - cosR, 1.0e-6));
                        float limb = 0.55 + 0.45 * sqrt(mu);
                        return disc * limb;
                    #endif
                #endif
            }

            // Integrates in-scattering along the ray segment inside the atmosphere.
            // Returns the Rayleigh + Mie colour before exposure. hitGround and
            // groundNormal describe a planet intersection; cameraTransmittance is
            // the extinction from the camera to the end of the segment.
            float3 ComputeAtmosphere(
                float3 camPos,
                float3 ray,
                float3 sunDir,
                float3 invWavelength,
                float kr4PI,
                float km4PI,
                float krESun,
                float kmESun,
                out bool hitGround,
                out float3 groundNormal,
                out float3 cameraTransmittance)
            {
                hitGround = false;
                groundNormal = float3(0.0, 1.0, 0.0);
                cameraTransmittance = 1.0;

                float camDist = length(camPos);
                float2 outerHit = RaySphere(camPos, ray, kOuterRadius);
                float2 groundHit = RaySphere(camPos, ray, kInnerRadius);

                float tStart;
                float tEnd;
                bool insideAtmosphere = camDist < kOuterRadius;

                if (insideAtmosphere)
                {
                    if (outerHit.y <= 0.0)
                        return 0.0;
                    tStart = 0.0;
                    tEnd = outerHit.y;
                    if (groundHit.x > 0.0)
                    {
                        tEnd = min(tEnd, groundHit.x);
                        hitGround = true;
                    }
                }
                else
                {
                    if (outerHit.y <= 0.0)
                        return 0.0;
                    tStart = max(outerHit.x, 0.0);
                    tEnd = outerHit.y;
                    if (groundHit.x > tStart)
                    {
                        tEnd = min(tEnd, groundHit.x);
                        hitGround = true;
                    }
                }

                if (tEnd <= tStart + 1.0e-6)
                    return 0.0;

                if (hitGround)
                    groundNormal = normalize(camPos + ray * tEnd);

                float distance = tEnd - tStart;
                int steps = (int)clamp(_Steps, 2.0, 16.0);
                float sampleLength = distance / (float)steps;
                float scaledLength = sampleLength * kScale;

                float3 startPos = camPos + ray * tStart;
                float startHeight = max(length(startPos), 1.0e-4);
                float startDepth = exp(kScaleOverScaleDepth * (kInnerRadius - startHeight));
                float startAngle = dot(ray, startPos) / startHeight;
                float startOffset = startDepth * ScaleDepth(startAngle);

                float3 sampleRay = ray * sampleLength;
                float3 samplePoint = startPos + sampleRay * 0.5;
                float3 frontColor = float3(0.0, 0.0, 0.0);
                float opticalDepth = 0.0;

                [loop]
                for (int i = 0; i < 16; i++)
                {
                    if (i >= steps)
                        break;

                    float height = max(length(samplePoint), 1.0e-4);
                    float depth = exp(kScaleOverScaleDepth * (kInnerRadius - height));
                    float lightAngle = dot(sunDir, samplePoint) / height;
                    float cameraAngle = dot(ray, samplePoint) / height;
                    float scatter = startOffset + depth * (ScaleDepth(lightAngle) - ScaleDepth(cameraAngle));
                    scatter = clamp(scatter, 0.0, kMaxScatter);

                    float3 attenuate = exp(-scatter * (invWavelength * kr4PI + km4PI));
                    frontColor += attenuate * (depth * scaledLength);
                    opticalDepth += depth * scaledLength;
                    samplePoint += sampleRay;
                }

                cameraTransmittance = exp(
                    -clamp(opticalDepth, 0.0, kMaxScatter) * (invWavelength * kr4PI + km4PI));

                float3 rayleighColor = frontColor * (invWavelength * krESun);
                float3 mieColor = frontColor * kmESun;

                float cosTheta = dot(ray, sunDir);
                float cos2 = cosTheta * cosTheta;
                float rayleighPhase = lerp(1.0, 0.75 + 0.75 * cos2, _RayleighPhaseAmount);
                // Chapter convention: the Mie phase is evaluated for the direction
                // from the sample back to the eye, i.e. -ray.
                float miePhase = GetMiePhase(-cosTheta, cos2, _MieG);

                return rayleighPhase * rayleighColor + miePhase * mieColor;
            }

            // Extinction from the camera to the top of the atmosphere along the
            // sun direction. Used for the sun disc; the sky loop already folds
            // the sun path into each sample's attenuate term.
            float3 ComputeSunTransmittance(float3 camPos, float3 sunDir, float3 invWavelength, float kr4PI, float km4PI)
            {
                float height = max(length(camPos), 1.0e-4);
                float depth = exp(kScaleOverScaleDepth * (kInnerRadius - height));
                float angle = dot(sunDir, camPos) / height;
                float od = depth * ScaleDepth(angle);
                return exp(-clamp(od, 0.0, kMaxScatter) * (invWavelength * kr4PI + km4PI));
            }

            // Unity fog retention at the camera far clip. This is the fraction of
            // the ground colour that survives fog; 0 means "fully fog colour".
            // _ProjectionParams.z is the far clip plane. The fog keywords and the
            // unity_Fog* globals are supplied by #pragma multi_compile_fog, so no
            // C# side is needed. When fog is off, all FOG_* keywords are undefined
            // and the ground is left untouched.
            float FarClipFogRetention()
            {
                #if defined(FOG_LINEAR) || defined(FOG_EXP) || defined(FOG_EXP2)
                    float farDist = _ProjectionParams.z;
                    #if defined(FOG_LINEAR)
                        return saturate(farDist * unity_FogParams.z + unity_FogParams.w);
                    #elif defined(FOG_EXP)
                        return exp2(-unity_FogParams.y * farDist);
                    #else // FOG_EXP2
                        float f = unity_FogParams.x * farDist;
                        return exp2(-f * f);
                    #endif
                #else
                    return 1.0;
                #endif
            }

            v2f vert(appdata_t v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);

                // v.vertex is the skybox cube direction. Unity renders it without
                // camera rotation in the object matrix, so this is a view/world
                // direction, not a camera-local one.
                float3 viewDir = normalize(mul((float3x3)unity_ObjectToWorld, v.vertex.xyz));
                float3 lightDir = _WorldSpaceLightPos0.xyz;
                if (dot(lightDir, lightDir) < 1.0e-8)
                    lightDir = _SunDirection.xyz;
                lightDir = normalize(lightDir);

                o.rayDirAbs = RotateByQuat(_FDMiOriginRot, viewDir);
                o.sunDirAbs = RotateByQuat(_FDMiOriginRot, lightDir);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float3 ray = normalize(i.rayDirAbs);
                float3 sunDir = normalize(i.sunDirAbs);

                // Absolute position in normalised planet radii. The material
                // default is 10 m above the surface for Scene view previews.
                float planetRadius = max(_PlanetRadius, 1.0);
                float3 camPos = _FDMiCameraAbs.xyz / planetRadius;

                float camDist = length(camPos);
                if (camDist < 0.5)
                {
                    // Material preview / no driver: put the camera 100 m up.
                    camPos = float3(0.0, kInnerRadius + 100.0 / planetRadius, 0.0);
                }
                else if (camDist < kInnerRadius)
                {
                    camPos = normalize(camPos) * kInnerRadius;
                }

                float3 skyTintGamma = COLOR_2_GAMMA(_SkyTint.rgb);
                float3 scatteringWavelength = lerp(
                    kDefaultScatteringWavelength - kVariableRangeForScatteringWavelength,
                    kDefaultScatteringWavelength + kVariableRangeForScatteringWavelength,
                    1.0 - skyTintGamma);
                float3 invWavelength = 1.0 / pow(scatteringWavelength, 4.0);

                float kr = lerp(0.0, 0.0025, pow(max(_AtmosphereThickness, 0.0), 2.5));
                float kr4PI = kr * 4.0 * PI;
                float km4PI = kMie * 4.0 * PI;
                float krESun = kr * kSunBrightness;
                float kmESun = kMie * kSunBrightness;

                bool hitGround;
                float3 groundNormal;
                float3 cameraTransmittance;
                float3 col = ComputeAtmosphere(
                    camPos, ray, sunDir, invWavelength,
                    kr4PI, km4PI, krESun, kmESun,
                    hitGround, groundNormal, cameraTransmittance);

                if (hitGround)
                {
                    // Fallback planet surface for high-altitude views. Near the
                    // ground the world's own geometry covers these rays.
                    float sunUp = max(dot(groundNormal, sunDir), 0.0);
                    float3 groundAlbedo = COLOR_2_LINEAR(_GroundColor.rgb);
                    float3 groundLit = groundAlbedo * (_LightColor0.rgb * sunUp + _GroundAmbient);
                    col += groundLit * cameraTransmittance;
                }
                else
                {
                    float3 sunTransmittance = ComputeSunTransmittance(
                        camPos, sunDir, invWavelength, kr4PI, km4PI);
                    float sunDisc = GetSunDisc(sunDir, ray);
                    col += sunDisc * _SunDiskIntensity * _LightColor0.rgb * sunTransmittance;
                }

                col = max(col, 0.0);
                col = 1.0 - exp(-_Exposure * col);
                col = LINEAR_2_OUTPUT(col);

                // Align only the planet sphere / ground tint with the scene fog.
                // The sky itself keeps the atmospheric horizon so the sun and
                // scattering are not swallowed by fog. Blending happens in the
                // final output colour space, so the result matches the fogged
                // scene geometry exactly (no tone-map on the fog colour).
                if (hitGround)
                {
                    float fogRetention = FarClipFogRetention();
                    col = lerp(unity_FogColor.rgb, col, fogRetention);
                }

                return fixed4(col, 1.0);
            }
            ENDCG
        }
    }

    Fallback Off
}
