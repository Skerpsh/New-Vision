// Copyright (c) 2026 New Vision contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEditor.XR.OpenXR;
using UnityEditor.XR.OpenXR.Features;
using System.Collections.Generic;

namespace NewVision.Editor
{
    /// <summary>
    /// Command line build: Unity.exe -batchmode -quit -projectPath ... -buildTarget Android
    ///   -executeMethod NewVision.Editor.NewVisionBuild.BuildAndroid [-output Builds/NewVision.apk]
    /// Builds the scenes enabled in Build Settings, same as File > Build.
    /// </summary>
    public static class NewVisionBuild
    {
        public static void BuildAndroid()
        {
            var args = Environment.GetCommandLineArgs();
            var outIndex = Array.IndexOf(args, "-output");
            var output = outIndex >= 0 && outIndex + 1 < args.Length ? args[outIndex + 1] : "Builds/NewVision.apk";

            EnableDepthFeatures();
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            EditorUserBuildSettings.buildAppBundle = false;
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = output,
                target = BuildTarget.Android,
                options = BuildOptions.None
            });
            Debug.Log($"[NewVisionBuild] {report.summary.result}: {output}, {report.summary.totalSize / (1024 * 1024)} MB, " +
                      $"{report.summary.totalTime.TotalSeconds:0} s, errors {report.summary.totalErrors}");
            if (report.summary.result != BuildResult.Succeeded)
            {
                EditorApplication.Exit(1);
            }
        }

        /// <summary>
        /// The depth map (EnvironmentDepthManager, used by scan vision and object distances) runs through
        /// Unity's Meta OpenXR package under the OpenXR loader, and only when its Session and Occlusion features
        /// are on for Android. Without them EnvironmentDepthManager.IsSupported is false on the headset.
        /// </summary>
        [MenuItem("New Vision/Enable Depth (OpenXR Meta features)")]
        public static void EnableDepthFeatures()
        {
            // Features of a newly added package only become part of the settings after a refresh
            FeatureHelpers.RefreshFeatures(BuildTargetGroup.Android);
            var settings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
            if (settings == null)
            {
                Debug.LogWarning("[NewVisionBuild] no OpenXR settings for Android");
                return;
            }
            foreach (var feature in settings.GetFeatures())
            {
                var type = feature.GetType().FullName ?? "";
                var wanted = type == "UnityEngine.XR.OpenXR.Features.Meta.ARSessionFeature" ||
                             type == "UnityEngine.XR.OpenXR.Features.Meta.AROcclusionFeature" ||
                             type == "UnityEngine.XR.OpenXR.Features.CompositionLayers.OpenXRCompositionLayersFeature";
                if (wanted && !feature.enabled)
                {
                    feature.enabled = true;
                    EditorUtility.SetDirty(feature);
                    Debug.Log($"[NewVisionBuild] enabled OpenXR feature {type}");
                }
                Debug.Log($"[NewVisionBuild] OpenXR feature {type}: {(feature.enabled ? "on" : "off")}");
            }

            // Whatever the newly enabled features still need: apply OpenXR's own automatic fixes, log the rest
            var issues = new List<OpenXRFeature.ValidationRule>();
            OpenXRProjectValidation.GetCurrentValidationIssues(issues, BuildTargetGroup.Android);
            foreach (var issue in issues)
            {
                var fix = issue.error && issue.fixIt != null && issue.fixItAutomatic;
                Debug.Log($"[NewVisionBuild] OpenXR validation ({(issue.error ? "error" : "warning")}): {issue.message}" +
                          (fix ? " -> fixing" : ""));
                if (fix)
                {
                    issue.fixIt();
                }
            }
            AssetDatabase.SaveAssets();
        }
    }
}
