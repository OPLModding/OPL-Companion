using System;
using System.Reflection;
using UnityEngine;

#nullable disable

namespace OPLServerBanners.OPLArena;

// Use TLAN's existing bloom profile. Only enable the camera path needed to
// display HDR emission while a red beacon is active, restoring it afterwards.
internal sealed class SydneySirenCameraState
{
    private Camera _camera;
    private bool _originalHdr;
    private bool _changedPostProcessing;
    private Component _additionalData;
    private PropertyInfo _postProcessing;

    internal Camera Prepare(bool active)
    {
        Camera camera = active ? Camera.main : null;
        if (camera == _camera) return camera;
        Restore();
        if (camera == null) return null;

        _camera = camera;
        _originalHdr = camera.allowHDR;
        camera.allowHDR = true;
        Type dataType = Type.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime");
        if (dataType != null)
        {
            _additionalData = camera.GetComponent(dataType);
            _postProcessing = dataType.GetProperty("renderPostProcessing", BindingFlags.Public | BindingFlags.Instance);
            if (_additionalData != null && _postProcessing != null && _postProcessing.CanRead && _postProcessing.CanWrite &&
                _postProcessing.GetValue(_additionalData, null) is bool enabled && !enabled)
            {
                _postProcessing.SetValue(_additionalData, true, null);
                _changedPostProcessing = true;
            }
        }
        return camera;
    }

    internal void Restore()
    {
        if (_camera != null && !_originalHdr && _camera.allowHDR) _camera.allowHDR = false;
        if (_changedPostProcessing && _additionalData != null && _postProcessing != null &&
            _postProcessing.GetValue(_additionalData, null) is bool enabled && enabled)
            _postProcessing.SetValue(_additionalData, false, null);
        _camera = null;
        _additionalData = null;
        _postProcessing = null;
        _changedPostProcessing = false;
    }
}
