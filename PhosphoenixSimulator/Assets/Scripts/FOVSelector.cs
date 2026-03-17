using UnityEngine;
using Varjo.XR;
using System;
using System.Net.Sockets;
using UnityEngine.Rendering;

using Debug = UnityEngine.Debug;

/// <summary>
/// Reads the undistorted left-eye camera feed from VSTBackgroundAsyncRequest,
/// encodes to JPEG, and sends to Python over UDP together with gaze coordinates.
///
/// On startup, sends a CONFIG packet so Python knows the crop dimensions
/// without needing them hardcoded.
///
/// CONFIG packet format (10 bytes):
///   [0]    = 0xFD (CONFIG opcode)
///   [1..4] = cropWidth  (int32, little-endian)
///   [5..8] = cropHeight (int32, little-endian)
///   [9]    = reserved (0x00)
/// </summary>
public class FOVSelector : MonoBehaviour
{
    [Header("References")]
    public VSTBackgroundAsyncRequest vstCapture;
    public PhospheneRenderer phospheneRenderer;

    // These (constant) variables are needed for cropping
    private float view_angle = 16;
    private float fovDegreeVarjoHori = 115;
    private float fovDegreeVarjoVert = 90;
    private float resolutionPixelsHori = 2880;
    private float resolutionPixelsVert = 2720;
    private int cropWidthPixels;
    private int cropHeightPixels;

    [Header("UDP (Unity -> Python)")]
    public string pythonIP = "127.0.0.1";
    public int pythonPort = 5000;
    public int jpegQuality = 75;
    public int chunkSize = 8000;

    private UdpClient sendClient;
    private const byte FRAME_START = 0xFF;
    private const byte CONFIG_OPCODE = 0xFD;
    private int frameId = 0;

    [Header("Gaze mapping (Inspector-tuned)")]
    public float transfactX = 1f;
    public float transfactY = 1f;

    // Frame dimensions
    private int frameWidth;
    private int frameHeight;

    // Track which VST frame we last processed
    private int lastProcessedFrame = -1;

    // Flags
    private bool sendingActive = false;
    private bool configSent = false;

    void Start()
    {
        if (vstCapture == null)
        {
            Debug.LogError("[FOVSelector] VSTBackgroundAsyncRequest reference is not assigned!");
            enabled = false;
            return;
        }

        Camera mainCam = Camera.main;
        frameWidth = mainCam.pixelWidth;
        frameHeight = mainCam.pixelHeight;
        Debug.Log($"[FOVSelector] Main camera dimensions: {frameWidth}x{frameHeight}");

        // Determine the resolution of the cropped image
        cropWidthPixels = return_cropWidthPixels();
        cropHeightPixels = return_cropHeightPixels();
        if (cropWidthPixels <= 0) cropWidthPixels = frameWidth;
        if (cropHeightPixels <= 0) cropHeightPixels = frameHeight;
        Debug.Log($"[FOVSelector] Crop dimensions: {cropWidthPixels}x{cropHeightPixels}");

        // UDP socket
        sendClient = new UdpClient();
        sendClient.Client.SendBufferSize = 2 * 1024 * 1024;
    }

    void Update()
    {
        if (sendingActive)
        {
            // Send config packet once before first frame
            if (!configSent)
            {
                SendConfigPacket();
                configSent = true;
            }

            CaptureAndSend();
        }
        else if (phospheneRenderer.isPythonActive() && !sendingActive)
        {
            sendingActive = true;
        }
    }

    // ----------------------------------------------------------------
    //  Config: send crop dimensions to Python
    // ----------------------------------------------------------------
    private void SendConfigPacket()
    {
        // 10 bytes: opcode(1) + cropWidth(4) + cropHeight(4) + reserved(1)
        byte[] pkt = new byte[10];
        pkt[0] = CONFIG_OPCODE;
        BitConverter.GetBytes(cropWidthPixels).CopyTo(pkt, 1);
        BitConverter.GetBytes(cropHeightPixels).CopyTo(pkt, 5);
        pkt[9] = 0x00;

        sendClient.Send(pkt, pkt.Length, pythonIP, pythonPort);
        Debug.Log($"[FOVSelector] Sent config to Python: crop={cropWidthPixels}x{cropHeightPixels}");
    }

    // ----------------------------------------------------------------
    //  Capture: read the undistorted left-eye frame and send to Python
    // ----------------------------------------------------------------
    private void CaptureAndSend()
    {
        int currentFrame = vstCapture.FrameCounter;
        if (currentFrame == lastProcessedFrame) return;
        lastProcessedFrame = currentFrame;

        RenderTexture rt = vstCapture.LeftEyeUndistorted;
        if (rt == null) return;

        AsyncGPUReadback.Request(rt, 0, TextureFormat.RGB24, req =>
        {
            if (req.hasError) return;

            var tmp = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
            tmp.LoadRawTextureData(req.GetData<byte>());
            tmp.Apply(false);

            byte[] jpeg = tmp.EncodeToJPG(jpegQuality);
            UnityEngine.Object.Destroy(tmp);

            Vector3 gazePoint = VarjoEyeTracking.GetGaze().gaze.forward;
            SendFrameInChunks(jpeg, gazePoint.x, gazePoint.y);
        });
    }

    // ----------------------------------------------------------------
    //  UDP chunked send
    // ----------------------------------------------------------------
    private void SendFrameInChunks(byte[] jpegData, float gazeX, float gazeY)
    {
        int id = frameId++;
        int totalChunks = Mathf.CeilToInt((float)jpegData.Length / chunkSize);

        for (int i = 0; i < totalChunks; i++)
        {
            int offset = i * chunkSize;
            int sz = Mathf.Min(chunkSize, jpegData.Length - offset);

            byte[] packet = new byte[21 + sz];
            packet[0] = FRAME_START;

            BitConverter.GetBytes(id).CopyTo(packet, 1);
            BitConverter.GetBytes(i).CopyTo(packet, 5);
            BitConverter.GetBytes(totalChunks).CopyTo(packet, 9);
            BitConverter.GetBytes(gazeX).CopyTo(packet, 13);
            BitConverter.GetBytes(gazeY).CopyTo(packet, 17);

            Buffer.BlockCopy(jpegData, offset, packet, 21, sz);
            sendClient.Send(packet, packet.Length, pythonIP, pythonPort);
        }
    }

    private void SendShutdown()
    {
        if (sendClient == null) return;
        byte[] pkt = new byte[] { 0xFE };
        try { sendClient.Send(pkt, pkt.Length, pythonIP, pythonPort); } catch { }
    }

    // ----------------------------------------------------------------
    //  Crop size helpers
    // ----------------------------------------------------------------
    public int return_cropWidthPixels()
    {
        return (int)(Math.Round(view_angle / fovDegreeVarjoHori * resolutionPixelsHori));
    }

    public int return_cropHeightPixels()
    {
        return (int)(Math.Round(view_angle / fovDegreeVarjoVert * resolutionPixelsVert));
    }

    // ----------------------------------------------------------------
    //  Public getters used by PhospheneRenderer
    // ----------------------------------------------------------------
    public float GetfovDegreeVarjoHori() => fovDegreeVarjoHori;
    public float GetfovDegreeVarjoVert() => fovDegreeVarjoVert;
    public float GetViewAngle() => view_angle;
    public float GetResolutionPixelsHori() => resolutionPixelsHori;
    public float GetResolutionPixelsVert() => resolutionPixelsVert;
    public float getFrameWidth() => frameWidth;
    public float getFrameHeight() => frameHeight;

    // ----------------------------------------------------------------
    //  Cleanup
    // ----------------------------------------------------------------
    void OnDestroy()
    {
        try { AsyncGPUReadback.WaitAllRequests(); } catch { }
        SendShutdown();
        try { sendClient?.Close(); } catch { }
    }
}