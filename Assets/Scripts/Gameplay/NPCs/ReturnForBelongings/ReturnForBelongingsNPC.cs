using SIRMED.Gameplay.Hotspots;
using SIRMED.Gameplay.NPCs;
using SIRMED.Managers;
using UnityEngine;

/// <summary>
/// Doña María (vecina que insiste en devolverse a la casa por sus cosas, N4; modelo VecinoUno).
/// Flujo del documento de diálogos (personaje 4, allí "Don Hernán"):
///   1. En el hotspot, dos preguntas encadenadas (NpcDialogueData.nextOnCorrect): "Se me quedó el
///      televisor…" y "Pero es el esfuerzo de años…". Al responder bien la segunda, el Director da el
///      consejo S5 (isCommunityHelp en el primer diálogo, sin deferDirectorAdvice).
///   2. Ella asiente (trigger "Yes") y, pasados agreeDelay segundos, camina sola por la ruta de
///      evacuación hasta el punto de encuentro (MeetingPointPath); allí se queda mirando al jugador.
///   Respuesta incorrecta: trigger "Incorrect" (se escabulle hacia la casa y vuelve a su sitio).
///
/// Animator (AC_DonaMaria): Float "Speed" (1 caminando, 0 detenida), Trigger "Yes", Trigger "Incorrect".
/// Sin controller asignado no anima, pero el flujo funciona igual.
///
/// También lo usa Carlos (vecino que se acerca a la quebrada, N3; modelo VecinoDos): mismo flujo con tres
/// preguntas encadenadas ("Ayuda Carlos" → 2 → 3) y su propio controller (AC_Carlos) con los mismos parámetros.
///
/// Con escort asignado (Doña María → bombero): al responder bien la cadena el bombero llega a su lado
/// (FirefighterNPC.BeginEscort), dice "Hizo lo correcto quedándose en la ruta…", y al cerrarlo el Director
/// da S5 (el primer diálogo debe tener deferDirectorAdvice) y ella camina al punto de encuentro con el
/// bombero detrás. Sin escort (Carlos) el flujo es el de arriba.
///
/// Por nivel (desde 2026-12-01): se ve desde visibleFromStage (N1) en reposo, sin poder tocarse
/// (Collider y HotspotController apagados: no hay botón ni punto en el minimapa). Desde el nivel de su
/// HotspotData.requiredStage (Carlos N3, Doña María N4) en adelante se activa el comportamiento de arriba.
/// Animator: Bool "Alerta" (false = estado de reposo por defecto; true = pasa a asustada/MiraAlrededor).
/// Sin ese parámetro el flujo funciona, pero en reposo se vería la animación de siempre.
/// </summary>
[RequireComponent(typeof(HotspotController))]
public class ReturnForBelongingsNPC : MonoBehaviour
{
    [Header("References")]
    [SerializeField] private HotspotController controller;
    [SerializeField] private Animator animator;

    [Header("Movimiento")]
    [SerializeField] private float walkSpeed = 1.2f;
    [SerializeField] private float turnSpeed = 200f;
    [Tooltip("Segundos entre el gesto de \"sí\" y el primer paso hacia el punto de encuentro.")]
    [SerializeField] private float agreeDelay = 2f;

    [Header("Bombero (opcional)")]
    [Tooltip("Si se asigna, el bombero llega, dice su línea y la acompaña al punto de encuentro.\n" +
             "El primer diálogo debe tener deferDirectorAdvice: S5 sale después de la línea del bombero.")]
    [SerializeField] private FirefighterNPC escort;
    [Tooltip("Segundos entre la línea del bombero y el primer paso.")]
    [SerializeField] private float afterEscortDelay = 0.5f;

    [Header("Nivel de riesgo")]
    [Tooltip("Desde este nivel se ve en reposo (1 = N1). Antes, oculto.")]
    [SerializeField] private int visibleFromStage = 1;
    [Tooltip("Desde este nivel se le puede ayudar y pasa a su animación de alerta.\n" +
             "-1 = el requiredStage de su HotspotData (Carlos 3, Doña María 4).")]
    [SerializeField] private int interactiveFromStage = -1;

    private enum State { Idle, WaitingEscort, Agreeing, Walking, Arrived }
    private State _state = State.Idle;
    private float _timer;
    private Transform _camera;

    private readonly MeetingPointPath _path = new MeetingPointPath();
    private static readonly int SpeedParam = Animator.StringToHash("Speed");
    private static readonly int YesParam = Animator.StringToHash("Yes");
    private static readonly int IncorrectParam = Animator.StringToHash("Incorrect");
    private static readonly int AlertParam = Animator.StringToHash("Alerta");

    private void Awake()
    {
        // La visibilidad por nivel la maneja este script: HotspotController no debe apagar el hotspot.
        // Se fija en Awake para que ya valga cuando corra el Start del controller.
        controller.KeepVisible = true;
    }

    private void Start()
    {
        if (StageManager.Instance != null)
        {
            StageManager.Instance.OnStageChanged += OnStageChanged;
            ApplyStage((int)StageManager.Instance.CurrentStage);
        }
    }

    private void OnDestroy()
    {
        if (StageManager.Instance != null) StageManager.Instance.OnStageChanged -= OnStageChanged;
    }

    private void OnStageChanged(StageManager.Stage previous, StageManager.Stage current) => ApplyStage((int)current);

    private int InteractiveFrom =>
        interactiveFromStage >= 0 ? interactiveFromStage
        : controller.data != null && controller.data.requiredStage >= 0 ? controller.data.requiredStage
        : visibleFromStage;

    /// <summary>
    /// Antes de visibleFromStage: oculto. Hasta InteractiveFrom: en reposo y sin poder tocarse.
    /// Después: el flujo de ayuda. Una vez ayudado(a) ya no se toca (sigue su camino).
    /// </summary>
    private void ApplyStage(int stage)
    {
        if (_state != State.Idle) return;

        bool visible = stage >= visibleFromStage;
        if (gameObject.activeSelf != visible) gameObject.SetActive(visible);
        if (!visible) return;

        bool interactive = stage >= InteractiveFrom;
        // Sin controller habilitado no está en ActiveHotspots (minimapa) y no se registra en el HUD;
        // sin Collider el raycast de HotspotsActivator no lo encuentra.
        controller.enabled = interactive;
        if (controller.TryGetComponent(out Collider tapCollider)) tapCollider.enabled = interactive;
        // Después de SetActive(true) el Animator vuelve a sus valores por defecto: siempre se reasigna.
        if (HasParam(AlertParam, AnimatorControllerParameterType.Bool)) animator.SetBool(AlertParam, interactive);
    }

    private void OnEnable()
    {
        controller.correctNpcDialogue += OnCorrectDialogue;
        controller.incorrectNpcDialogue += OnIncorrectDialogue;
    }

    private void OnDisable()
    {
        controller.correctNpcDialogue -= OnCorrectDialogue;
        controller.incorrectNpcDialogue -= OnIncorrectDialogue;
        _path.Unsubscribe();
    }

    private void OnCorrectDialogue()
    {
        if (_state != State.Idle) return;
        controller.enabled = false;
        controller.KeepVisible = true; // ya lo es desde Awake; se deja por claridad
        // HotspotsActivator activa por raycast contra el Collider aunque el controller esté deshabilitado.
        if (controller.TryGetComponent(out Collider tapCollider)) tapCollider.enabled = false;

        Trigger(YesParam);
        if (escort != null)
        {
            _state = State.WaitingEscort;
            escort.BeginEscort(animator.transform, controller.transform.parent, OnEscortLineDone);
            return;
        }
        _state = State.Agreeing;
        _timer = agreeDelay;
    }

    private void OnEscortLineDone()
    {
        SIRMED.Gameplay.Director.DirectorAdviceController.Instance?.NotifyCommunityHelpCorrect();
        _state = State.Agreeing;
        _timer = afterEscortDelay;
    }

    private void OnIncorrectDialogue()
    {
        if (_state == State.Idle) Trigger(IncorrectParam);
    }

    private void Update()
    {
        switch (_state)
        {
            case State.WaitingEscort:
                FacePlayer();
                break;

            case State.Agreeing:
                FacePlayer();
                _timer -= Time.deltaTime;
                if (_timer <= 0f) StartWalking();
                break;

            case State.Walking:
                _path.Step(animator.transform, walkSpeed, turnSpeed);
                if (_path.Finished)
                {
                    _state = State.Arrived;
                    _path.Unsubscribe();
                    SetSpeed(0f);
                    if (escort != null) escort.EndEscort();
                }
                break;

            case State.Arrived:
                FacePlayer();
                break;
        }
    }

    private void StartWalking()
    {
        Transform model = animator.transform;
        float groundOffset = model.position.y - controller.transform.position.y;
        if (!_path.Build(model.position, groundOffset))
        {
            Debug.Log($"[{name}] Sin ruta ni punto de encuentro anclados: se queda donde está.", this);
            _state = State.Arrived;
            if (escort != null) escort.EndEscort();
            return;
        }

        Debug.Log($"[{name}] Camino al punto de encuentro: {_path.Count} puntos.", this);
        _state = State.Walking;
        SetSpeed(1f);
    }

    private void FacePlayer()
    {
        if (_camera == null && Camera.main != null) _camera = Camera.main.transform;
        if (_camera != null)
            MeetingPointPath.Turn(animator.transform, _camera.position - animator.transform.position, turnSpeed);
    }

    // Sin controller (o sin el parámetro) no se toca el Animator: evita avisos en consola.
    private bool HasParam(int hash, AnimatorControllerParameterType type)
    {
        if (animator == null || animator.runtimeAnimatorController == null) return false;
        foreach (AnimatorControllerParameter p in animator.parameters)
            if (p.nameHash == hash && p.type == type) return true;
        return false;
    }

    private void SetSpeed(float value)
    {
        if (HasParam(SpeedParam, AnimatorControllerParameterType.Float)) animator.SetFloat(SpeedParam, value);
    }

    private void Trigger(int hash)
    {
        if (HasParam(hash, AnimatorControllerParameterType.Trigger)) animator.SetTrigger(hash);
    }
}
