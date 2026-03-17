using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Varjo.XR;

public class StartMR : MonoBehaviour
{
    void Start()
    {
        VarjoMixedReality.StartRender();
    }
    void OnDestroy()
    {
        VarjoMixedReality.StopRender();
        Debug.Log("[VarjoVSTSetup] Video see-through rendering stopped.");
    }
    
}
