using TMPro;
using UnityEngine;
using UnityEngine.Video;

public class VideoIntroController : MonoBehaviour
{
    public static VideoIntroController instance;

    [SerializeField] private VideoPlayer player;
    [SerializeField] private GameObject rawVideo;
    [SerializeField] private GameObject mapPanel;
    [SerializeField] private TextMeshProUGUI skipText;

    private int taps = 0;

    private void Awake()
    {
        instance = this;

        rawVideo.SetActive(false);
        skipText.enabled = false;

        Screen.sleepTimeout = SleepTimeout.NeverSleep;
    }

    private void Start()
    {
        player.Prepare();
    }

    public void PlayVideo()
    {
        mapPanel.SetActive(false);
        rawVideo.SetActive(true);

        player.Play();
        player.loopPointReached += OnVideoFinished;
    }

    public void TapSkip()
    {
        skipText.enabled = true;
        taps++;

        if (taps >= 2)
        {
            OnVideoFinished(null);
        }
    }

    private void OnVideoFinished(VideoPlayer source)
    {
        player.Stop();
        PopUpController.Instance.OpenScene();
    }
}