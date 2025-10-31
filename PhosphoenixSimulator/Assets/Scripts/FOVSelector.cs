using UnityEngine;
using UnityEngine.UI;
using Varjo;
using Varjo.XR;
using System.IO;
using System;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Collections.Generic;
using YamlDotNet.Serialization;
using YamlDotNet.RepresentationModel;

using Debug = UnityEngine.Debug;
using SysDebug = System.Diagnostics.Debug;

using System.IO.MemoryMappedFiles;
using System.Numerics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.Rendering;
using Vector3 = UnityEngine.Vector3;

public class FOVSelector : MonoBehaviour
{
    public Camera vrCamera;                     // Reference to the Camera
    public PhospheneRenderer phospheneRenderer; // To communicate with the scripts rendering the phosphenes

    // These (constant) variables are needed for cropping
    private float view_angle = 16;
    private float fovDegreeVarjoHori = 115;
    private float fovDegreeVarjoVert = 90;
    private float resolutionPixelsHori = 2880;
    private float resolutionPixelsVert = 2720;
    private int cropWidthPixels;                // Width of the cropped region in pixels
    private int cropHeightPixels;               // Height of the cropped region in pixels

    [Header("Gaze mapping (Inspector-tuned)")]
    public float transfactX = 1f;                    // For converting coordinates of the gaze point
    public float transfactY = 1f;                    // For converting coordinates of the gaze point

    //These variables are needed during the cropping
    private RenderTexture renderTexture;         // renderTexture for storing the live camera data
    private byte[] imageData;                   // Variable to store final data that is being transmitted
    private int frameWidth;
    private int frameHeight;
    
    // Coordinates of the gaze point in pixels
    private float gazeCoordX;
    private float gazeCoordY;
    

    // === Shared memory (Unity -> Python) ===
    private const int HeaderSize = 64;
    private string inPath = Path.Combine(Path.GetTempPath(), "Phos_Shared_In.bin");
    private MemoryMappedFile mmfOut;
    private MemoryMappedViewAccessor accOut;

    // cached header values
    private ushort shmW, shmH, shmC;
    private ulong shmDataSize;
    private ushort shmIndex;


    //Flags
    private bool sendingActive = false;
    private const ushort FLAG_QUIT = 1;
    // private bool isParallelProcessing = false;
    
    
    void Start()
    {
        
        vrCamera.fieldOfView = Camera.main.fieldOfView;
        Debug.Log(vrCamera.fieldOfView);

        // Get the width and height of the original frame
        frameWidth = vrCamera.pixelWidth;
        frameHeight = vrCamera.pixelHeight;
        Debug.LogFormat($"Camera dimensions: {frameWidth}x{frameHeight}");
        int channels = 3; // RGB

        // Link camera and texture where the live camera data is applied
        renderTexture = new RenderTexture(frameWidth, frameHeight, 24);
        vrCamera.targetTexture = renderTexture;
        Texture2D captureTexture = new Texture2D(frameWidth, frameHeight, TextureFormat.RGB24, false);

        // Determine the resolution of the cropped image to correspond with the correct field of view
        cropWidthPixels = return_cropWidthPixels();
        cropHeightPixels = return_cropHeightPixels();

        if (cropWidthPixels <= 0) cropWidthPixels = frameWidth;
        if (cropHeightPixels <= 0) cropHeightPixels = frameHeight;

        /* ---- Shared Memory Initialization ---- */
        ulong dataSize = (ulong)(frameWidth * frameHeight * channels);
        long totalSize = HeaderSize + (long)(dataSize * 2);
        
        // Cached values
        shmDataSize = dataSize;
        shmIndex = 0;


        // Create memory mapping
        mmfOut = MemoryMappedFile.CreateNew("Phos_Shared_In", totalSize, MemoryMappedFileAccess.ReadWrite);
        accOut = mmfOut.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);

        // Header
        accOut.Write(0, 0x50484F53);       // MAGIC "PHOS"
        accOut.Write(4, (ushort)frameWidth);
        accOut.Write(6, (ushort)frameHeight);
        accOut.Write(8, (ushort)channels);
        accOut.Write(10, (ushort)0);       // active_index
        accOut.Write(12, (ulong)0);        // frame_counter
        accOut.Write(20, (ulong)dataSize); // data_size
        accOut.Write(50, (ushort)0);       // QUIT flag
        accOut.Flush();
    }

       void Update()
    { 
        if(sendingActive)
        {
            // Stopwatch timer = new Stopwatch();
            // timer.Start();
            captureAndPrepareImage(); // This is where the actual cropping happens
            // timer.Stop();
            // Debug.LogFormat($"Time to capture frame: {timer.ElapsedMilliseconds} ms");
            
        }
        else if(phospheneRenderer.isPythonActive() && !sendingActive)
        {
            sendingActive = true;
        }
    }

    public int return_cropWidthPixels()
    {
        // The width of the cropped image in pixels corresponding to predefined vof assuming no camera distortion
        return (int)(Math.Round(view_angle / fovDegreeVarjoHori * resolutionPixelsHori));
    }

    public int return_cropHeightPixels()
    {
        // The height of the cropped image in pixels corresponding to predefined vof assuming no camera distortion
        return (int)(Math.Round(view_angle / fovDegreeVarjoVert * resolutionPixelsVert));
    }

    unsafe void UnsafeCopyToMMF(NativeArray<byte> src, float gazeX, float gazeY)
    {
        if (accOut == null){Debug.LogFormat($"accOut is not defined"); return;}
        if (!src.IsCreated || src.Length == 0 || shmDataSize == 0){Debug.LogFormat($"src is not defined"); return;}
        
        // compute target buffer once per frame
        int next =  shmIndex ^ 1; // TODO: toggle 0/1 without reading the accessor
        long bufOffset = HeaderSize + (long)shmDataSize * next;

        byte* basePtr = null;
        accOut.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
        try
        {
            byte* dst = basePtr + bufOffset;
            void* srcPtr = src.GetUnsafeReadOnlyPtr();
            Buffer.MemoryCopy(srcPtr, dst, shmDataSize, shmDataSize);
        }
        finally
        {
            accOut.SafeMemoryMappedViewHandle.ReleasePointer();
        }

        // write gaze + header last
        if (next == 0){ accOut.Write(28, gazeX); accOut.Write(32, gazeY); }
        else          { accOut.Write(36, gazeX); accOut.Write(40, gazeY); }

        // increment frame counter and flip active buffer as the very last step
        ulong fc; accOut.Read(12, out fc);
        accOut.Write(12, fc + 1);
        // cachedActiveIdx = (ushort)next;
        accOut.Write(10, (ushort) next);
        shmIndex ^= 1;
    }
    private void captureAndPrepareImage()
    {
        vrCamera.Render();
        
        AsyncGPUReadback.Request(renderTexture, 0, TextureFormat.RGB24, req => {
            if (req.hasError) return;
            var data = req.GetData<byte>();   // NativeArray<byte> with the pixels
            Vector3 gazePoint = VarjoEyeTracking.GetGaze().gaze.forward;
            UnsafeCopyToMMF(data, 
                (gazePoint.x * transfactX + 0.6f) / 1.2f * frameWidth,
                (-gazePoint.y * transfactY + 0.6f) / 1.2f * frameHeight);            // see section 3
        });
    }

    void OnDestroy()
    {     
        try { AsyncGPUReadback.WaitAllRequests(); } catch { }

        ushort flags = 0; accOut?.Read(50, out flags);
        accOut?.Write(50, (ushort)(flags | FLAG_QUIT));
        
        try
        {
            if (vrCamera != null) vrCamera.targetTexture = null;
            if (renderTexture != null) { renderTexture.Release(); renderTexture = null; }
        } catch { }

        try { accOut?.Dispose(); } catch { }
        accOut = null;

        try { mmfOut?.Dispose(); } catch { }
        mmfOut = null;
    }

}