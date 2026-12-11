namespace SIRMED.Managers
{
    using Cysharp.Threading.Tasks;
    using SIRMED.Utils;
    using System;
    using System.Threading;
    using Unity.Splines.Examples;
    using UnityEngine;
    using UnityEngine.Rendering;
    using UnityEngine.Rendering.Universal;

    /// <summary>
    /// VisualEffectsStageController — Iluminación/niebla/partículas por etapa.
    ///
    /// Patrón idéntico a AudioStageManager:
    ///   - Singleton + DontDestroyOnLoad
    ///   - Se suscribe a StageManager.OnStageChanged
    ///   - Configuración serializada por etapa (6 entradas: Intro → Etapa5)
    ///
    /// Nota de portado (SATCS → SIRMED_AR): en el proyecto WebGL original esta
    /// clase también cambiaba el material del skybox por etapa. En AR real el
    /// fondo de cámara se renderiza antes que los objetos opacos
    /// (CameraBackgroundRenderingMode.BeforeOpaques, ver HotspotSurveyController),
    /// así que el skybox queda completamente tapado por el feed de la cámara real
    /// y cambiarlo no tiene ningún efecto visible. Por eso se eliminó el campo
    /// skyboxMaterial y el modo ambiente "Skybox" (que dependía de él); los
    /// presets por etapa usan FlatColor, que sí afecta la iluminación de los
    /// objetos 3D virtuales (hotspots, marcadores, NPCs) aunque el cielo real
    /// nunca cambie. sunLight (color/intensidad) y niebla se conservan igual
    /// porque también afectan a los objetos virtuales.
    ///
    /// Setup en escena:
    ///   1. Crear GameObject vacío "VisualEffectsStageController" en la raíz.
    ///   2. Adjuntar este script.
    ///   3. Asignar stageConfigs con 6 entradas en el Inspector.
    ///   4. (Opcional) Arrastrar la Directional Light a sunLight.
    ///   5. (Post-processing) Crear un Volume Profile por etapa
    ///      (Assets > Create > Rendering > Volume Profile) y asignarlo en
    ///      postProcessProfile. No hace falta poner Volumes en la escena: esta
    ///      clase crea un Volume global por perfil como hijo suyo (así funciona
    ///      desde el prefab Managers sin referencias de escena) y hace crossfade
    ///      de weight entre la etapa anterior y la nueva.
    ///
    /// Post-processing en AR: el fondo de cámara lo dibuja la misma cámara, así
    /// que el post afecta TODO el frame (calle real + objetos virtuales); la UI
    /// en Screen Space Overlay no se ve afectada. El URP Asset está en
    /// "Volume Update Mode = Via Scripting" y sin HDR (ajustes de rendimiento),
    /// por eso esta clase llama a UpdateVolumeStack() solo al aplicar/transicionar
    /// y el post de la cámara se enciende solo en las etapas que tienen perfil
    /// (un perfil vacío, sin overrides, cuenta como "sin perfil").
    ///
    /// Convivencia con HDRLightEstimation: si hay uno activo en escena y el
    /// dispositivo ya entrega estimación de luz real, esta clase deja de
    /// escribir el sol y el ambiente directamente — en su lugar le pasa
    /// sunColor/sunIntensity/ambientIntensity como tinte y multiplicadores
    /// sobre la luz real (SetStageModulation). Intro/Etapa1 (1.0) quedan como
    /// base neutra = luz real tal cual. Sin estimación, comportamiento de siempre.
    /// </summary>
    public class VisualEffectsStageController : MonoBehaviour
    {
        // ── Singleton ─────────────────────────────────────────────────────────────
        public static VisualEffectsStageController Instance { get; private set; }

        // ── Modo de ambiente ──────────────────────────────────────────────────────
        public enum AmbientSourceMode
        {
            /// <summary>Color plano. Usa ambientColor × ambientIntensity. Afecta objetos 3D virtuales.</summary>
            FlatColor,
            /// <summary>Trilight: sky/equator/ground por separado.</summary>
            Trilight
        }

        [Serializable]
        public class ParticleSystems
        {
            public ParticleSystem particle;
            public float rateOverTime;
            public float simulationSpeed;
            public ParticleSystemStopBehavior stopBehavior;
        }

        // ── Datos visuales por etapa ──────────────────────────────────────────────
        [Serializable]
        public class StageVisualConfig
        {
            [Tooltip("Nombre descriptivo (solo visual en el Inspector)")]
            public string stageName;

            // ── Iluminación Ambiental ─────────────────────────────────────────────
            [Header("Iluminación Ambiental (afecta objetos 3D virtuales)")]
            [Tooltip("FlatColor: color × intensidad. Trilight: sky/equator/ground.")]
            public AmbientSourceMode ambientMode = AmbientSourceMode.FlatColor;

            [Tooltip("Color de luz ambiental (solo modo FlatColor).")]
            public Color ambientColor = new(0.2f, 0.2f, 0.2f);

            [Tooltip("Intensidad de la luz ambiental (0–8).")]
            [Range(0f, 8f)]
            public float ambientIntensity = 1f;

            [Tooltip("Sky color — solo modo Trilight.")]
            public Color ambientSkyColor = new(0.5f, 0.7f, 1.0f);
            [Tooltip("Equator color — solo modo Trilight.")]
            public Color ambientEquatorColor = new(0.4f, 0.4f, 0.4f);
            [Tooltip("Ground color — solo modo Trilight.")]
            public Color ambientGroundColor = new(0.2f, 0.2f, 0.1f);

            // ── Sol (Directional Light) ───────────────────────────────────────────
            [Header("Sol (Directional Light) — afecta objetos 3D virtuales")]
            [Tooltip("Color del sol para esta etapa. Alpha ignorado.")]
            public Color sunColor = Color.white;

            [Tooltip("Intensidad del sol (0–2).")]
            [Range(0f, 2f)]
            public float sunIntensity = 1f;

            // ── Niebla ────────────────────────────────────────────────────────────
            [Header("Niebla (afecta objetos 3D virtuales, no el fondo de cámara real)")]
            [Tooltip("Activar niebla en esta etapa.")]
            public bool enableFog = false;

            [Tooltip("Color de la niebla.")]
            public Color fogColor = new(0.5f, 0.5f, 0.5f);

            [Tooltip("Densidad de la niebla (modo Exponential).")]
            [Range(0f, 0.1f)]
            public float fogDensity = 0.02f;
            [Range(0, 1)]
            public float fogSphere = 0;
            [Range(0, 1)] public float rainFog;

            // ── Post-processing ───────────────────────────────────────────────────
            [Header("Post-processing (URP Volume)")]
            [Tooltip("Volume Profile de esta etapa (Color Adjustments, Vignette, White Balance…). " +
                     "Vacío = sin post en esta etapa. Al activar la etapa su weight sube a 1 y el " +
                     "de la anterior baja a 0. Es un asset: se puede compartir entre escenas/sitios.")]
            public VolumeProfile postProcessProfile;
            [Tooltip("Duración del crossfade de post-processing (segundos).")]
            [Range(0f, 3f)]
            public float ppFadeDuration = 1.0f;

            // ── Personajes (NPC) ──────────────────────────────────────────────────
            [Header("Personajes (shader SIRMED_Character)")]
            [Tooltip("Luz de relleno propia de los NPC (emisión = textura × valor). Evita que se vuelvan silueta cuando sol/ambiente bajan.")]
            [Range(0f, 1f)]
            public float characterFill = 0.15f;

            [Tooltip("Intensidad del borde Fresnel de los NPC, para separar la silueta de la niebla.")]
            [Range(0f, 2f)]
            public float characterRim = 0f;

            // ── Camera ────────────────────────────────────────────────────────────
            public float cameraFarPlane = 125;

            // ── Partículas ────────────────────────────────────────────────────────
            [Header("Partículas")]
            [Tooltip("Sistemas de partículas a ACTIVAR en esta etapa (p.ej. lluvia, chispas).")]
            public ParticleSystems[] particlesToPlay;

            [Tooltip("Sistemas de partículas a DETENER al entrar a esta etapa.")]
            public ParticleSystems[] particlesToStop;

            // ── Clouds ────────────────────────────────────────────────────────────
            [Header("Clouds")]
            public float cloudsAlpha = 0;
            [Range(0, 1)] public float cloudsColor = 1;
            [Range(0, 1)] public float cloudLayerR;
            [Range(0, 1)] public float cloudLayerG;
            [Range(0, 1)] public float cloudLayerB;
            [Range(0, 1)] public float cloudLayerA;

            // ── Wet Floor ─────────────────────────────────────────────────────────
            [Header("Wet Floot")]
            public float wetFloorRipples;
            public float wetFloorWaves;
            [ColorUsage(false)] public Color wetFlootColor;

            // ── River ─────────────────────────────────────────────────────────────
            [Header("River")]
            public float riverMulti;
            [Range(0, 1)] public float riverSmoothness;
            public float riverTargetSpeed;
            public Vector2 riverTiling;
            public float riverAlpha;
            [Range(0, 8)] public float riverLOD;
            [Range(0, 1)] public float riverFlatLerp;
            public float loftMulty;
            public float loftCurveDepth;
            [Range(1, 10)] public float loftCurvePower;
            public float waterStainMulti;
            public float waterStainAlpha;

            // ── Transición ────────────────────────────────────────────────────────
            [Header("Transición")]
            [Tooltip("Duración del fade de iluminación y niebla al entrar a esta etapa (segundos).")]
            [Range(0f, 5f)]
            public float transitionDuration = 1.5f;
        }

        // ── Inspector ─────────────────────────────────────────────────────────────
        [Header("Configuración por etapa")]
        [Tooltip("5 entradas: índice 0=Intro, 1=Etapa1 … 4=Etapa4.")]
        public StageVisualConfig[] stageConfigs = new StageVisualConfig[]
        {
            new() { stageName = "Intro",  ambientIntensity = 1.0f, sunIntensity = 1.0f,  sunColor = new Color(1.0f, 0.95f, 0.85f), transitionDuration = 1.0f },
            new() { stageName = "Etapa1", ambientIntensity = 1.0f, sunIntensity = 1.0f,  sunColor = new Color(1.0f, 0.95f, 0.85f), transitionDuration = 1.5f },
            new() { stageName = "Etapa2", ambientIntensity = 0.8f, sunIntensity = 0.7f,  sunColor = new Color(0.9f, 0.9f, 0.95f),  enableFog = true, fogDensity = 0.01f, transitionDuration = 2.0f },
            new() { stageName = "Etapa3", ambientIntensity = 0.5f, sunIntensity = 0.4f,  sunColor = new Color(0.7f, 0.75f, 0.9f),  enableFog = true, fogDensity = 0.03f, transitionDuration = 1.0f },
            new() { stageName = "Etapa4", ambientIntensity = 0.3f, sunIntensity = 0.25f, sunColor = new Color(0.5f, 0.55f, 0.7f),  enableFog = true, fogDensity = 0.05f, transitionDuration = 0.8f }
        };

        [Header("Referencias")]
        [Tooltip("Directional Light de la escena. Se busca automáticamente si queda vacío.")]
        public Light sunLight;
        public Material clouds;
        public Material fogSphere;
        public Transform fogTransform;
        public Material rain;
        public Material wetFloor;
        public Material river;
        public LoftRoadBehaviour riverLoft;
        public Material waterStain;

        [Header("Post-processing")]
        [Tooltip("Prioridad de los Volumes por etapa (por encima de cualquier Volume global de la escena).")]
        public float volumePriority = 10f;

        [Header("Debug")]
        public bool debugLogs = false;

        // ── Internos ──────────────────────────────────────────────────────────────
        private CancellationTokenSource _cts = new();
        private int _currentStageIndex = -1;

        // Un Volume global por etapa (índice = etapa), creado en Awake a partir
        // de stageConfigs[i].postProcessProfile. null si la etapa no tiene perfil.
        private Volume[] _stageVolumes;
        private Camera _postCamera;
        private UniversalAdditionalCameraData _postCameraData;

        // Valores de sol/ambiente de la etapa actual (lo que se interpola en las
        // transiciones). No se leen de sunLight porque con HDRLightEstimation
        // activo la luz contiene estimación real × estos valores.
        private Color _stageSunColor = Color.white;
        private float _stageSunIntensity = 1f;
        private float _stageAmbientIntensity = 1f;

        // Globales del shader SIRMED_Character (propiedades con Scope = Global
        // en el Shader Graph; no existen en el material).
        private static readonly int CharacterFillId = Shader.PropertyToID("_SIRMED_CharacterFill");
        private static readonly int CharacterRimId = Shader.PropertyToID("_SIRMED_CharacterRim");
        private float _stageCharacterFill;
        private float _stageCharacterRim;

        private float targetSpeedMultiplier = 1f;
        private float accumulatedTime;
        private readonly int _RiverTime = Shader.PropertyToID("_RiverTime");

        // ── Lifecycle ─────────────────────────────────────────────────────────────
        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            //DontDestroyOnLoad(gameObject);

            CreateStageVolumes();
        }

        private void Start()
        {
            if (sunLight == null)
                sunLight = FindAnyObjectByType<Light>();

            if (StageManager.Instance != null)
                StageManager.Instance.OnStageChanged += OnStageChanged;

            // Aplicar visuals de la etapa inicial sin transición
            if (StageManager.Instance != null)
                ApplyVisuals((int)StageManager.Instance.CurrentStage, fade: false);
        }

        private void OnDestroy()
        {
            if (StageManager.Instance != null)
                StageManager.Instance.OnStageChanged -= OnStageChanged;
        }
        private void Update()
        {
            // ── River ─────────────────────────────────────────────────────────────
            accumulatedTime += Time.deltaTime * targetSpeedMultiplier;
            Shader.SetGlobalFloat(_RiverTime, accumulatedTime);
        }

        // ── Reacción al cambio de etapa ───────────────────────────────────────────
        private void OnStageChanged(StageManager.Stage previous, StageManager.Stage current)
        {
            ApplyVisuals((int)current, fade: true);
        }

        // ── API pública ───────────────────────────────────────────────────────────
        /// <summary>Fuerza un cambio de visuals a una etapa concreta (sin necesidad de cambiar de Stage).</summary>
        public void ForceApplyStage(int stageIndex, bool fade = true)
        {
            ApplyVisuals(stageIndex, fade);
        }

        // ── Lógica principal ──────────────────────────────────────────────────────
        private void ApplyVisuals(int stageIndex, bool fade)
        {
            if (stageConfigs == null || stageIndex < 0 || stageIndex >= stageConfigs.Length) return;

            StageVisualConfig config = stageConfigs[stageIndex];
            if (config == null) return;

            if (debugLogs)
                Debug.Log($"[VisualFX] Etapa {stageIndex}: {config.stageName} | fade={fade}");

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            // ── Modo ambiente: flat o trilight ─────────────────────────────────────
            ApplyAmbientMode(config);

            // ── Partículas: inmediatas ────────────────────────────────────────────
            ApplyParticles(config);

            // ── Post-processing: fade entre volúmenes ─────────────────────────────
            CrossfadePostProcessVolume(stageIndex, config.ppFadeDuration, fade);

            // ── Camera ────────────────────────────────────────────────────────────
            CameraFarPlaneRoutine(config).Forget();

            // ── Iluminación y niebla: con o sin fade ──────────────────────────────
            if (fade && config.transitionDuration > 0f)
                LightTransitionRoutine(config).Forget();
            else
                ApplyImmediateLightValues(config);

            // ── Clouds ────────────────────────────────────────────────────────────
            CloudsRoutine(config).Forget();

            // ── Wet Floor ─────────────────────────────────────────────────────────
            WetFloorRoutine(config).Forget();

            // ── Rain ──────────────────────────────────────────────────────────────
            RainRoutine(config).Forget();

            // ── River ─────────────────────────────────────────────────────────────
            RiverRoutine(config).Forget();

            _currentStageIndex = stageIndex;
        }

        // ── Ambient mode ──────────────────────────────────────────────────────────
        private void ApplyAmbientMode(StageVisualConfig config)
        {
            // El ambiente real (armónicos esféricos) lo pone HDRLightEstimation,
            // modulado por ambientIntensity vía SetStageModulation.
            if (HDRLightEstimation.Instance != null && HDRLightEstimation.Instance.ProvidesAmbient)
                return;

            switch (config.ambientMode)
            {
                case AmbientSourceMode.Trilight:
                    RenderSettings.ambientMode = AmbientMode.Trilight;
                    RenderSettings.ambientSkyColor = config.ambientSkyColor * config.ambientIntensity;
                    RenderSettings.ambientEquatorColor = config.ambientEquatorColor * config.ambientIntensity;
                    RenderSettings.ambientGroundColor = config.ambientGroundColor * config.ambientIntensity;
                    break;

                default: // FlatColor
                    RenderSettings.ambientMode = AmbientMode.Flat;
                    RenderSettings.ambientLight = config.ambientColor * config.ambientIntensity;
                    break;
            }
        }

        // ── Post-processing (URP Volumes) ─────────────────────────────────────────
        private void CreateStageVolumes()
        {
            if (stageConfigs == null) return;
            _stageVolumes = new Volume[stageConfigs.Length];

            for (int i = 0; i < stageConfigs.Length; i++)
            {
                // Un perfil sin overrides cuenta como "sin post": no enciende nada.
                VolumeProfile profile = stageConfigs[i]?.postProcessProfile;
                if (profile == null || profile.components.Count == 0) continue;

                GameObject go = new($"PP_{i}_{stageConfigs[i].stageName}");
                go.transform.SetParent(transform, false);
                go.layer = gameObject.layer; // debe estar en el Volume Mask de la cámara (Default)

                Volume vol = go.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = volumePriority;
                vol.sharedProfile = profile; // sharedProfile: no clona el asset
                vol.weight = 0f;
                go.SetActive(false);
                _stageVolumes[i] = vol;
            }
        }

        private Volume GetStageVolume(int index)
        {
            return (_stageVolumes != null && index >= 0 && index < _stageVolumes.Length)
                ? _stageVolumes[index]
                : null;
        }

        /// <summary>
        /// Busca la cámara principal (cambia tras LoadScene porque este objeto es
        /// DontDestroyOnLoad).
        /// </summary>
        private bool EnsurePostCamera()
        {
            if (_postCamera == null)
            {
                _postCamera = Camera.main;
                _postCameraData = _postCamera != null ? _postCamera.GetUniversalAdditionalCameraData() : null;
            }
            return _postCameraData != null;
        }

        private void SetOnlyVolumeActive(Volume target)
        {
            if (_stageVolumes == null) return;

            foreach (Volume v in _stageVolumes)
            {
                if (v == null) continue;
                bool on = v == target;
                v.weight = on ? 1f : 0f;
                v.gameObject.SetActive(on);
            }
        }

        private void CrossfadePostProcessVolume(int targetIndex, float duration, bool fade)
        {
            if (!EnsurePostCamera()) return;

            Volume targetVol = GetStageVolume(targetIndex);
            Volume prevVol = GetStageVolume(_currentStageIndex);

            if (!fade || duration <= 0f || prevVol == targetVol)
            {
                SetOnlyVolumeActive(targetVol);
                return;
            }

            PPFadeRoutine(prevVol, targetVol, duration).Forget();
        }

        private async UniTaskVoid PPFadeRoutine(Volume from, Volume to, float duration)
        {
            // Si se interrumpió un fade anterior puede quedar un tercer volumen a medias.
            float fromStart = from != null && from.gameObject.activeSelf ? from.weight : 0f;
            float toStart = to != null && to.gameObject.activeSelf ? to.weight : 0f;
            foreach (Volume v in _stageVolumes)
            {
                if (v == null || v == from || v == to) continue;
                v.weight = 0f;
                v.gameObject.SetActive(false);
            }
            if (to != null) to.gameObject.SetActive(true);

            float elapsed = 0f;
            while (elapsed < duration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / duration));

                if (from != null) from.weight = Mathf.Lerp(fromStart, 0f, t);
                if (to != null) to.weight = Mathf.Lerp(toStart, 1f, t);

                await UniTask.Yield(cancellationToken: _cts.Token);
            }

            SetOnlyVolumeActive(to);
        }

        // ── Partículas ────────────────────────────────────────────────────────────
        private void ApplyParticles(StageVisualConfig config)
        {
            if (config.particlesToStop != null)
            {
                foreach (ParticleSystems ps in config.particlesToStop)
                {
                    if (ps.particle == null) continue;
                    ps.particle.Stop(true, ps.stopBehavior);
                }
            }

            if (config.particlesToPlay != null)
            {
                foreach (ParticleSystems ps in config.particlesToPlay)
                {
                    if (ps.particle == null) continue;
                    ps.particle.gameObject.SetActive(true);

                    ParticleSystem.MainModule mainModule = ps.particle.main;
                    mainModule.simulationSpeed = ps.simulationSpeed;

                    ParticleSystem.EmissionModule emissionModule = ps.particle.emission;
                    emissionModule.rateOverTime = ps.rateOverTime;

                    if (!ps.particle.isPlaying) ps.particle.Play();
                }
            }
        }

        // ── Valores de luz / niebla ───────────────────────────────────────────────
        private void ApplyImmediateLightValues(StageVisualConfig config)
        {
            RenderSettings.fog = config.enableFog;
            RenderSettings.fogColor = config.fogColor;
            RenderSettings.fogDensity = config.fogDensity;
            RenderSettings.fogMode = FogMode.ExponentialSquared;

            ApplySunValues(config.sunColor, config.sunIntensity, config.ambientIntensity);
            ApplyCharacterLighting(config.characterFill, config.characterRim);
        }

        private void ApplyCharacterLighting(float fill, float rim)
        {
            _stageCharacterFill = fill;
            _stageCharacterRim = rim;
            Shader.SetGlobalFloat(CharacterFillId, fill);
            Shader.SetGlobalFloat(CharacterRimId, rim);
        }

        /// <summary>
        /// Aplica sol/ambiente de la etapa: como modulación sobre la luz real si
        /// HDRLightEstimation está entregando estimación, o directo a sunLight si no.
        /// </summary>
        private void ApplySunValues(Color sunColor, float sunIntensity, float ambientIntensity)
        {
            _stageSunColor = sunColor;
            _stageSunIntensity = sunIntensity;
            _stageAmbientIntensity = ambientIntensity;

            HDRLightEstimation hdr = HDRLightEstimation.Instance;
            if (hdr != null)
                hdr.SetStageModulation(sunColor, sunIntensity, ambientIntensity);

            bool lightDrivenByEstimate = hdr != null && hdr.HasLightEstimate && hdr.TargetLight == sunLight;
            if (sunLight != null && !lightDrivenByEstimate)
            {
                sunLight.color = sunColor;
                sunLight.intensity = sunIntensity;
            }
        }

        private async UniTaskVoid LightTransitionRoutine(StageVisualConfig target)
        {
            float duration = target.transitionDuration;
            float elapsed = 0f;

            // Capturar valores de inicio
            Color startFogColor = RenderSettings.fogColor;
            float startFogDensity = RenderSettings.fogDensity;
            Color startSunColor = _stageSunColor;
            float startSunIntensity = _stageSunIntensity;
            float startAmbientIntensity = _stageAmbientIntensity;
            float startCharacterFill = _stageCharacterFill;
            float startCharacterRim = _stageCharacterRim;

            float endFogDensity = target.enableFog ? target.fogDensity : 0f;
            if (target.enableFog) RenderSettings.fog = true;

            while (elapsed < duration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / duration));

                RenderSettings.fogColor = Color.Lerp(startFogColor, target.fogColor, t);
                RenderSettings.fogDensity = Mathf.Lerp(startFogDensity, endFogDensity, t);

                ApplySunValues(
                    Color.Lerp(startSunColor, target.sunColor, t),
                    Mathf.Lerp(startSunIntensity, target.sunIntensity, t),
                    Mathf.Lerp(startAmbientIntensity, target.ambientIntensity, t));

                ApplyCharacterLighting(
                    Mathf.Lerp(startCharacterFill, target.characterFill, t),
                    Mathf.Lerp(startCharacterRim, target.characterRim, t));

                await UniTask.Yield(cancellationToken: _cts.Token);
            }

            ApplyImmediateLightValues(target);
            if (!target.enableFog) RenderSettings.fog = false;
        }

        private async UniTaskVoid CameraFarPlaneRoutine(StageVisualConfig target)
        {
            float startFarPlane = _postCamera.farClipPlane;
            float startFog = fogSphere.GetFloat("_Alpha");

            float elapsed = 0f;
            while (elapsed < target.transitionDuration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / target.transitionDuration));

                _postCamera.farClipPlane = Mathf.Lerp(startFarPlane, target.cameraFarPlane, t);

                // liked fog with camera farClipPlane
                fogTransform.localScale = (_postCamera.farClipPlane - 6) * 2 * Vector3.one;
                fogSphere.SetFloat("_Alpha", Mathf.Lerp(startFog, target.fogSphere, t));

                await UniTask.Yield(cancellationToken: _cts.Token);
            }
        }

        private async UniTaskVoid CloudsRoutine(StageVisualConfig target)
        {
            float startCloudsAlpha = clouds.GetFloat("_Alpha_Power");
            float startCloudsColor = clouds.GetFloat("_Color");
            float startCloudLayerR = clouds.GetFloat("_Layer_R");
            float startCloudLayerG = clouds.GetFloat("_Layer_G");
            float startCloudLayerB = clouds.GetFloat("_Layer_B");
            float startCloudLayerA = clouds.GetFloat("_Layer_A");

            float elapsed = 0f;
            while (elapsed < target.transitionDuration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / target.transitionDuration));

                clouds.SetFloat("_Alpha_Power", Mathf.Lerp(startCloudsAlpha, target.cloudsAlpha, t));
                clouds.SetFloat("_Color", Mathf.Lerp(startCloudsColor, target.cloudsColor, t));
                clouds.SetFloat("_Layer_R", Mathf.Lerp(startCloudLayerR, target.cloudLayerR, t));
                clouds.SetFloat("_Layer_G", Mathf.Lerp(startCloudLayerG, target.cloudLayerG, t));
                clouds.SetFloat("_Layer_B", Mathf.Lerp(startCloudLayerB, target.cloudLayerB, t));
                clouds.SetFloat("_Layer_A", Mathf.Lerp(startCloudLayerA, target.cloudLayerA, t));

                await UniTask.Yield(cancellationToken: _cts.Token);
            }
        }

        private async UniTaskVoid WetFloorRoutine(StageVisualConfig target)
        {
            float startRipples = wetFloor.GetFloat("_Ripples_Strength");
            float startWaves = wetFloor.GetFloat("_Waves_Strength");
            Color startColor = wetFloor.GetColor("_Color");

            float elapsed = 0f;
            while (elapsed < target.transitionDuration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / target.transitionDuration));

                wetFloor.SetFloat("_Ripples_Strength", Mathf.Lerp(startRipples, target.wetFloorRipples, t));
                wetFloor.SetFloat("_Waves_Strength", Mathf.Lerp(startWaves, target.wetFloorWaves, t));
                wetFloor.SetColor("_Color", Color.Lerp(startColor, target.wetFlootColor, t));

                await UniTask.Yield(cancellationToken: _cts.Token);
            }
        }

        private async UniTaskVoid RainRoutine(StageVisualConfig target)
        {
            float startFog = rain.GetFloat("_Fog");

            float elapsed = 0f;
            while (elapsed < target.transitionDuration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / target.transitionDuration));

                rain.SetFloat("_Fog", Mathf.Lerp(startFog, target.rainFog, t));

                await UniTask.Yield(cancellationToken: _cts.Token);
            }
        }

        private async UniTaskVoid RiverRoutine(StageVisualConfig target)
        {
            float startMulti = river.GetFloat("_Multi");
            float startSmoothness = river.GetFloat("_Smoothness");
            float startAlpha = river.GetFloat("_Alpha");
            Vector2 startTiling = river.GetVector("_Tiling");
            float startLOD = river.GetFloat("_LOD");
            float startFlat_Lerp = river.GetFloat("_Flat_Lerp");

            float startTargetSpeedMultiplier = targetSpeedMultiplier;
            float startRiverLoftMulty = riverLoft.WidthMultiplier;
            float startLoftCurveDepth = riverLoft.CurveDepth;
            float startLoftCurvePower = riverLoft.CurvePower;

            float startWaterStainPower = waterStain.GetFloat("_Multi");
            float startWaterStainAlpha = waterStain.GetFloat("_Alpha");

            float elapsed = 0f;
            while (elapsed < target.transitionDuration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / target.transitionDuration));

                river.SetFloat("_Multi", Mathf.Lerp(startMulti, target.riverMulti, t));
                river.SetFloat("_Smoothness", Mathf.Lerp(startSmoothness, target.riverSmoothness, t));
                river.SetFloat("_Alpha", Mathf.Lerp(startAlpha, target.riverAlpha, t));
                river.SetVector("_Tiling", Vector2.Lerp(startTiling, target.riverTiling, t));
                river.SetFloat("_LOD", Mathf.Lerp(startLOD, target.riverLOD, t));
                river.SetFloat("_Flat_Lerp", Mathf.Lerp(startFlat_Lerp, target.riverFlatLerp, t));

                targetSpeedMultiplier = Mathf.Lerp(startTargetSpeedMultiplier, target.riverTargetSpeed, t);
                riverLoft.WidthMultiplier = Mathf.Lerp(startRiverLoftMulty, target.loftMulty, t);
                riverLoft.CurveDepth = Mathf.Lerp(startLoftCurveDepth, target.loftCurveDepth, t);
                riverLoft.CurvePower = Mathf.Lerp(startLoftCurvePower, target.loftCurvePower, t);

                waterStain.SetFloat("_Multi", Mathf.Lerp(startWaterStainPower, target.waterStainMulti, t));
                waterStain.SetFloat("_Alpha", Mathf.Lerp(startWaterStainAlpha, target.waterStainAlpha, t));

                await UniTask.Yield(cancellationToken: _cts.Token);
            }
        }
    }
}