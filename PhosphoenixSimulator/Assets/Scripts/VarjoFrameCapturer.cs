using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Varjo.XR;

public class VarjoFrameCapturer : MonoBehaviour
{
    private VarjoCameraMetadataStream stream;
    
    // Start is called before the first frame update
    void Start()
    {
        
        stream = new VarjoCameraMetadataStream();
        
        if (!stream.IsSupported()) Debug.Log("VarjoCameraMetadataStream is not supported");

        stream.Start();

    }

    private void OnDestroy()
    {
        stream.Stop();
    }

    // Update is called once per frame
    void Update()
    {
        VarjoCameraMetadataStream.VarjoCameraMetadataFrame frame = stream.GetFrame();
    }
}
