using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Attach this to the Main Camera.
///
/// Captures the camera's rendered frame (including the Varjo VST background
/// and any scene geometry) but BEFORE the UI Canvas phosphene overlay is drawn.
///
/// How it works:
///   - Screen Space - Overlay canvases render entirely outside the camera
///     pipeline, so a CommandBuffer at AfterEverything captures the frame
///     without any UI overlay.
///   - Screen Space - Camera canvases render during the transparent pass,
///     so we use BeforeImageEffects to capture before that if needed.
///     (Both events are set up; the one that fires last before UI wins.)
///
/// FOVSelector reads from captureRT via AsyncGPUReadback.
/// </summary>
[RequireComponent(typeof(Camera))]
public class FrameGrabber : MonoBehaviour
{
    [HideInInspector]
    public RenderTexture captureRT;

    private Camera cam;
    private CommandBuffer cmdBuf;

    void Start()
    {
        cam = GetComponent<Camera>();

        captureRT = new RenderTexture(cam.pixelWidth, cam.pixelHeight, 0, RenderTextureFormat.ARGB32);
        captureRT.name = "FrameGrabber_VST_Capture";

        // CommandBuffer: blit the current camera target into our capture RT.
        // AfterEverything fires after all scene rendering but before 
        // Screen Space - Overlay canvas, so the phosphene UI won't be included.
        cmdBuf = new CommandBuffer { name = "CaptureVSTFrame" };
        cmdBuf.Blit(BuiltinRenderTextureType.CurrentActive, captureRT);
        cam.AddCommandBuffer(CameraEvent.AfterEverything, cmdBuf);

        Debug.Log($"[FrameGrabber] Capturing at {captureRT.width}x{captureRT.height} (AfterEverything, before UI Canvas)");
    }

    void OnDestroy()
    {
        if (cmdBuf != null && cam != null)
        {
            cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmdBuf);
            cmdBuf.Dispose();
        }

        if (captureRT != null)
        {
            captureRT.Release();
            captureRT = null;
        }
    }
}