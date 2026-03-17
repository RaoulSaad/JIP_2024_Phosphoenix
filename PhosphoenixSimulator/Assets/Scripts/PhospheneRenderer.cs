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
using Unity.Mathematics;
using UnityEngine.UI;

public class PhospheneRenderer : MonoBehaviour
{
    public FOVSelector fovSelector;     // To communicate with the scripts sending cropped images to Python
    private Config config;              // Data structure for storing configuration

    // Variables that will store the resolution of the received phosphene images
    private int cropWidthPixels;
    private int cropHeightPixels;

    [Header("UDP (Python -> Unity)")]
    public int receivePort = 5001;
    private UdpClient receiveClient;
    private Thread receiveThread;
    private volatile bool running;

    private Dictionary<int, byte[][]> phosChunks = new Dictionary<int, byte[][]>();
    private byte[] latestFrame;
    private volatile bool hasFrame;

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

    private Socket receiveSocket;
    
    private Stopwatch recvStopwatch = new Stopwatch();
    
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
        
        // receiveClient = new UdpClient(new IPEndPoint(IPAddress.Parse("0.0.0.0"), receivePort));
        // receiveClient.Client.ReceiveBufferSize = 2 * 1024 * 1024;
        // receiveClient.Client.ReceiveTimeout = 1000;
        // running = true;
        // receiveThread = new Thread(ReceiveLoop) { IsBackground = true };
        // receiveThread.Start();
        receiveSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        receiveSocket.ReceiveBufferSize = 2 * 1024 * 1024;
        receiveSocket.ReceiveTimeout = 1000;
        receiveSocket.Bind(new IPEndPoint(IPAddress.Parse("169.254.94.166"), receivePort));
    
        running = true;
        receiveThread = new Thread(ReceiveLoop) { IsBackground = true };
        receiveThread.Start();

        pythonActive = true;
        recvStopwatch.Start();
        
        int viewAngle = (int)fovSelector.GetViewAngle();
            
        int frameWidth = (int)fovSelector.getFrameWidth();
        int frameHeight = (int)fovSelector.getFrameHeight();
        
        int ppdX = (int)math.floor(frameWidth/ fovSelector.GetfovDegreeVarjoHori());
        int ppdY = (int)math.floor(frameHeight/fovSelector.GetfovDegreeVarjoVert());
        
        Debug.LogFormat($"[UNITY] Width: {frameWidth} Height: {frameHeight} ppd X: {ppdX} ppd Y: {ppdY} Angle: {viewAngle}");
        Debug.LogFormat($"[UNITY] Crop shape: {cropWidthPixels} * {cropHeightPixels}");
        

    }
    void Update()
    {
        
        if (hasFrame && latestFrame != null && latestFrame.Length == cropWidthPixels * cropHeightPixels)
        {
            texture.LoadRawTextureData(latestFrame);
            texture.Apply(false);
            hasFrame = false;
            recvStopwatch.Stop();
            Debug.Log("[UNITY] Recv time: " + recvStopwatch.ElapsedMilliseconds + "ms");
            recvStopwatch.Restart();
        }

        
    }
    
    void ReceiveLoop()
    {
        byte[] buffer = new byte[65535];
        
        Dictionary<int, (byte[] frame, int received, int total, int chunkSize)> frames = new();
        
        while (running)
        {
            int len;
            try { len = receiveSocket.Receive(buffer); }
            catch (SocketException ex)
            {
                if (ex.SocketErrorCode == SocketError.TimedOut) continue;
                Debug.LogError($"[UNITY] Socket error: {ex.SocketErrorCode}");
                continue;
            }
            catch { continue; }
            if (len < 13 || buffer[0] != 0xFF) continue;

            int frameId = BitConverter.ToInt32(buffer, 1);
            int idx = BitConverter.ToInt32(buffer, 5);
            int total = BitConverter.ToInt32(buffer, 9);
            int payloadLen = len - 13;

            if (!frames.TryGetValue(frameId, out var entry))
            {
                // First chunk: allocate the full frame buffer immediately
                // Total size = (total-1) * payloadLen + last chunk (may be smaller)
                // We allocate max possible, trim if needed
                entry = (new byte[total * payloadLen], 0, total, payloadLen);
                frames[frameId] = entry;
            }

            // Copy directly into final position — no intermediate per-chunk arrays
            int dstOffset = idx * entry.chunkSize;
            Buffer.BlockCopy(buffer, 13, entry.frame, dstOffset, payloadLen);
            entry.received++;
            frames[frameId] = entry;

            if (entry.received < entry.total) continue;
            
            // Trim if last chunk was smaller
            int actualSize = (total - 1) * entry.chunkSize + payloadLen;
            if (actualSize != entry.frame.Length)
            {
                var trimmed = new byte[actualSize];
                Buffer.BlockCopy(entry.frame, 0, trimmed, 0, actualSize);
                entry.frame = trimmed;
            }

            frames.Remove(frameId);

            if (frames.Count > 5)
            {
                int oldest = int.MaxValue;
                foreach (var k in frames.Keys) if (k < oldest) oldest = k;
                frames.Remove(oldest);
            }

            latestFrame = entry.frame;
            hasFrame = true;
        }
    }

    static byte[] SubArray(byte[] src, int offset, int count)
    {
        var dst = new byte[count];
        Buffer.BlockCopy(src, offset, dst, 0, count);
        return dst;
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
            Debug.LogFormat("Script Path: {0}\npythonDirPath: {1}\n, cropWidthPixels: {2}\n, cropHeightPixels: {3}\n", scriptPath, pythonDirPath, cropWidthPixels, cropHeightPixels);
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
        // kappenNu = true;
        // try { shmInThread?.Join(1000); } catch {}
        // var a = accIn; accIn = null;
        // try { a?.Dispose(); } catch {}
        // try { mmfIn?.Dispose(); } catch {}
        //
        // try { pythonProcess?.Kill(); } catch {}
        // try { pythonProcess?.Dispose(); } catch {}
        running = false;
        try { receiveThread?.Join(500); } catch {}
        // try { receiveClient?.Close(); } catch {}
        try { receiveSocket?.Close(); } catch {}
        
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
