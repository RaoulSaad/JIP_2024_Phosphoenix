using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using System.IO;
using UnityEngine.Serialization;
using Varjo;
using Varjo.XR;

public class ImageEyeTracking : MonoBehaviour
{

    // public RawImage blindnessImage;
    public RawImage phosphenesImage;
    private Vector2 newPivot;
    public float transfactX;
    public float transfactY;

    // Start is called before the first frame update
    void Start()
    {
        Vector3 gazePoint = VarjoEyeTracking.GetGaze().gaze.forward;

        
        // Uitsnede berekenen
        float xCenter = gazePoint.x * (5f/6f) * Screen.width * transfactX;
        float yCenter = gazePoint.y * (5f/6f) * Screen.height * transfactY;

        newPivot[0] = xCenter;
        newPivot[1] = yCenter;

        // blindnessImage.rectTransform.anchoredPosition = newPivot;
        phosphenesImage.rectTransform.anchoredPosition = newPivot;
    }

    // Update is called once per frame
    void Update()
    {
        Vector3 gazePoint = VarjoEyeTracking.GetGaze().gaze.forward;

        
        // Uitsnede berekenen
        float xCenter = (gazePoint.x * Screen.width * transfactX);
        float yCenter = (gazePoint.y * Screen.height * transfactX);
        // Debug.LogFormat($"gaze x: {gazePoint.x}");
        // Debug.LogFormat($"gaze y: {gazePoint.y}");
        // Debug.LogFormat($"xCenter: {xCenter}");
        // Debug.LogFormat($"yCenter: {yCenter}");
        // Debug.LogFormat($"screen width: {Screen.width}");
        // Debug.LogFormat($"screen height: {Screen.height}");
        
        newPivot[0] = xCenter;
        newPivot[1] = yCenter;

        // blindnessImage.rectTransform.anchoredPosition = newPivot;
        phosphenesImage.rectTransform.anchoredPosition = newPivot;
    }
}
