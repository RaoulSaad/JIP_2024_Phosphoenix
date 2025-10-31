using System.Diagnostics;
using System.IO;
using UnityEngine;
using System.Runtime.InteropServices;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.Collections.Generic;

using Debug = UnityEngine.Debug;
using SysDebug = System.Diagnostics.Debug;

using System.IO.MemoryMappedFiles;
using UnityEngine.UI;

public class PhospheneRenderer : MonoBehaviour
{
    public FOVSelector fovSelector;     // To communicate with the scripts sending cropped images to Python
    private Config config;              // Data structure for storing configuration

    // Variables that will store the resolution of the received phosphene images
    private int cropWidthPixels;
    private int cropHeightPixels;


    // === Shared memory (Python -> Unity) ===
    private const int HeaderSize = 64;
    private string outPath = Path.Combine(Path.GetTempPath(), "Phos_Shared_Out.bin");
    private const int Magic = 0x50484F53; // "PHOS"

    private MemoryMappedFile mmfIn;
    private MemoryMappedViewAccessor accIn;

    private ulong shmInDataSize;
    private Thread shmInThread;

    // Variables for activating the Python script
    private Process pythonProcess;
    private string shutdownFilePath;
    private string pythonDirPath;

    // Data storage and buffering
    public RenderTexture renderTexture; // Visible RenderTexture where phosphenes will be applied
    private Texture2D texture;          // Texture for storing phosphene images before applying them
    private byte[] receivedImageData;   // Variable to buffer incoming data
    
    public RawImage rawImage;
    
    private byte[] bufA, bufB;
    private byte[] latest;                 // atomically swapped
    private volatile bool countChange = false;

    // Flags
    private bool pythonActive = false;
    private bool kappenNu = false;

    
    void Start()
    {
        pythonDirPath = Application.streamingAssetsPath;

        // Remove Shutdown file to ensure python will keep running
        shutdownFilePath = $"{pythonDirPath}/shutdown.txt";
        if (File.Exists(shutdownFilePath))
        {
            File.Delete(shutdownFilePath);
        }

        // Load config with conda environment name and python script name
        LoadConfig();

        // resolulu
        cropWidthPixels = fovSelector.return_cropWidthPixels();
        cropHeightPixels = fovSelector.return_cropHeightPixels();
        
        

        // Initialize variables
        texture = new Texture2D(cropWidthPixels, cropHeightPixels, TextureFormat.Alpha8, false);
        // receivedImageData = new byte[cropWidthPixels * cropHeightPixels]; //correct resolulu
        rawImage.texture = texture;
        
        ulong dataSize = (ulong)(cropWidthPixels * cropHeightPixels);
        long totalSize = HeaderSize + (long)(dataSize * 2);

        mmfIn = MemoryMappedFile.CreateNew("Phos_Shared_Out", totalSize, MemoryMappedFileAccess.ReadWrite);
        accIn = mmfIn.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        
        // Frame reading variables
        shmInDataSize = dataSize;
        bufA = new byte[(int)shmInDataSize];
        bufB = new byte[(int)shmInDataSize];
        receivedImageData = bufA;
        
        
        RunPythonScript();
        // Thread.Sleep(6000);

        try
        {
            // 1) Wait until MAGIC appears (Python writes it when ready)
            int tries = 0;
            int magic = 0;
            do
            {
                accIn.Read(0, out magic);
                if (magic == Magic) break;
                Thread.Sleep(5);
                tries++;
            } while (tries < 2000);

            if (magic != Magic)
            {
                Debug.LogWarning("Phos IN header MAGIC not set by Python (timeout). Will keep waiting in loop.");
            }

            // 2) Read header fields (width, height, channels, data_size)
            accIn.Read(4, out ushort w);
            accIn.Read(6, out ushort h);
            accIn.Read(8, out ushort ch);
            accIn.Read(20, out ulong ds);

            if (w > 0 && h > 0 && ch == 1 && ds == (ulong)(w * h * 1))
            {
                cropWidthPixels  = w;
                cropHeightPixels = h;

                shmInDataSize = ds;

                // 3) Start background thread that polls the header and copies the active buffer
                shmInThread = new Thread(ReadSharedInLoop) { IsBackground = true };
                shmInThread.Start();

                Debug.Log($"Shared memory IN ready (Python->Unity). w={w} h={h} ch={ch} bytes={ds}");
            }
            else
            {
                Debug.LogWarning($"Phos IN header unexpected. w={w} h={h} ch={ch} ds={ds}");
            }

            // Signal to the sender (FOVSelector) that Python transport is up
            pythonActive = true;
        }
        catch (Exception e)
        {
            Debug.LogError("Shared memory IN init error: " + e.Message);
        }

    }
    void Update()
    {
        
        if (countChange)
        {
            var frame = latest;
            if (!ReferenceEquals(frame, null) && frame.Length == receivedImageData.Length)
            {
                receivedImageData = frame;
                ApplyReceivedImage();
            }
            countChange = false;
        }
        
    }

    // Main thread function to apply the received image to a texture
    private void ApplyReceivedImage()
    {
        texture.LoadRawTextureData(receivedImageData);
        texture.Apply(false);
    }

    private void LoadConfig()
    {
        string configPath = pythonDirPath + "/config.json";
        if (File.Exists(configPath))
        {
            string json = File.ReadAllText(configPath);
            config = JsonUtility.FromJson<Config>(json);
        }
        else
        {
            Debug.LogError("Config file not found: " + configPath);
        }
    }

    private void RunPythonScript()
    {
        if (config == null)
        {
            Debug.LogError("Config not loaded.");
            return;
        }

        ProcessStartInfo processInfo = new ProcessStartInfo();
        string scriptPath = Path.Combine(pythonDirPath, config.pythonScript);

        if (config.operatingSystem == "macOS")
        {
            string condaActivate = "source " + config.baseCondaPath + "/bin/activate " + config.condaEnvPath;
            processInfo.FileName = "/bin/bash";
            processInfo.Arguments = $"-c \"{condaActivate} && exec python {scriptPath} '{shutdownFilePath}' '{pythonDirPath}'\" {cropWidthPixels} {cropHeightPixels}";
        }
        else if (config.operatingSystem == "Windows")
        {
            string condaActivate = "conda activate " + config.condaEnvPath;
            processInfo.FileName = "cmd.exe";
            processInfo.Arguments = $"/C \"{condaActivate} && python -u \"{scriptPath}\" \"{shutdownFilePath}\" \"{pythonDirPath}\" {cropWidthPixels} {cropHeightPixels}\"";
        }
        else
        {
            Debug.LogError("Unknown operating system");
            return;
        }

        processInfo.RedirectStandardOutput = true;
        processInfo.RedirectStandardError = true;
        processInfo.UseShellExecute = false;
        processInfo.CreateNoWindow = true;

        pythonProcess = new Process { StartInfo = processInfo };

        pythonProcess.OutputDataReceived += (sender, args) =>
        {
            if (!string.IsNullOrEmpty(args.Data))
            {
                Debug.Log(args.Data);
            }
        };

        pythonProcess.ErrorDataReceived += (sender, args) =>
        {
            if (!string.IsNullOrEmpty(args.Data))
            {
                Debug.LogError(args.Data);
            }
        };

        pythonProcess.Start();
        pythonProcess.BeginOutputReadLine();
        pythonProcess.BeginErrorReadLine();
    }

    private void OnDestroy()
    {
        // // flag to stop background process that receives phosphene images
        kappenNu = true;
        try { shmInThread?.Join(1000); } catch {}
        var a = accIn; accIn = null;
        try { a?.Dispose(); } catch {}
        try { mmfIn?.Dispose(); } catch {}

        try { pythonProcess?.Kill(); } catch {}
        try { pythonProcess?.Dispose(); } catch {}
        
    }

    public bool isPythonActive()
    {
        return pythonActive;
    }

    private bool CompareArrays(byte[] a1, byte[] a2)
    {
        if (a1.Length != a2.Length)
        {
            return false;
        }

        for (int i = 0; i < a1.Length; i++)
        {
            if (a1[i] != a2[i])
                return false;
        }
        return true;
    }

    private unsafe void ReadSharedInLoop()
    {
        try
        {
            ulong lastCounter = 0;

            byte[] dst = bufA;

            long off0 = HeaderSize;
            long off1 = HeaderSize + (long)shmInDataSize;
            while (!kappenNu)
            {
                if (accIn == null) { Thread.Sleep(1); continue; }

                accIn.Read(12, out ulong counter);
                if (counter == 0 || counter == lastCounter) { Thread.Sleep(1); continue; }

                accIn.Read(10, out ushort active);
                long bufOffset = (active == 0) ?  off0 : off1;
                
                byte* basePtr = null;
                accIn.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
                try
                {
                    // include the view’s PointerOffset
                    byte* src = basePtr + accIn.PointerOffset + bufOffset;
                    fixed (byte* pDst = dst)
                    {
                        Buffer.MemoryCopy(src, pDst, shmInDataSize, shmInDataSize);
                        
                    }
                }
                finally
                {
                    accIn.SafeMemoryMappedViewHandle.ReleasePointer();
                }
                
                latest = dst;
                countChange = true;
                dst = ReferenceEquals(dst, bufA) ? bufB : bufA;
                lastCounter = counter;
            }
        }
        catch (Exception ex)
        {
            Debug.LogError("Shared IN loop error: " + ex.Message);
        }
    }
}

// This class will store some configuration settings
[System.Serializable]
public class Config
{
    public string baseCondaPath;
    public string condaEnvPath;
    public string pythonScript;
    public string operatingSystem; //Supported: "Windows" and "macOS"
}
