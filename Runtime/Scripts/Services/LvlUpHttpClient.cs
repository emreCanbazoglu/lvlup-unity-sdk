using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using LvlUp.Models;
using Newtonsoft.Json;

namespace LvlUp.Services
{
    /// <summary>
    /// HTTP client for LvlUp API communication
    /// </summary>
    public class LvlUpHttpClient
    {
        private readonly string _baseUrl;
        private readonly string _apiKey;
        private readonly float _timeout;
        private readonly bool _debugLogs;

        public LvlUpHttpClient(string baseUrl, string apiKey, float timeout = 30f, bool debugLogs = false)
        {
            _baseUrl = baseUrl.TrimEnd('/');
            _apiKey = apiKey;
            _timeout = timeout;
            _debugLogs = debugLogs;
        }

        /// <summary>
        /// Send a GET request. Optional <paramref name="extraHeaders"/> are added on top of the
        /// default headers (used e.g. to pass X-Device-Ad-Id on the remote config fetch).
        /// </summary>
        public IEnumerator Get<T>(string endpoint, Action<ApiResponse<T>> callback, Dictionary<string, string> extraHeaders = null)
        {
            string url = $"{_baseUrl}/{endpoint.TrimStart('/')}";

            if (_debugLogs)
                Debug.Log($"[LvlUp] GET {url}");

            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                request.timeout = (int)_timeout;
                request.SetRequestHeader("X-API-Key", _apiKey);
                request.SetRequestHeader("Content-Type", "application/json");

                if (extraHeaders != null)
                {
                    foreach (var header in extraHeaders)
                    {
                        if (!string.IsNullOrEmpty(header.Key) && !string.IsNullOrEmpty(header.Value))
                            request.SetRequestHeader(header.Key, header.Value);
                    }
                }

                yield return request.SendWebRequest();

                var response = HandleResponse<T>(request);
                callback?.Invoke(response);
            }
        }

        /// <summary>
        /// Send a POST request
        /// </summary>
        public IEnumerator Post<T>(string endpoint, object body, Action<ApiResponse<T>> callback)
        {
            string url = $"{_baseUrl}/{endpoint.TrimStart('/')}";
            // Use empty object {} if body is null, instead of "null" string
            string jsonBody = body == null ? "{}" : JsonConvert.SerializeObject(body);

            if (_debugLogs)
                Debug.Log($"[LvlUp] POST {url}\nBody: {jsonBody}");

            using (UnityWebRequest request = new UnityWebRequest(url, "POST"))
            {
                byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonBody);
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.timeout = (int)_timeout;
                request.SetRequestHeader("X-API-Key", _apiKey);
                request.SetRequestHeader("Content-Type", "application/json");

                yield return request.SendWebRequest();

                var response = HandleResponse<T>(request);
                callback?.Invoke(response);
            }
        }

        /// <summary>
        /// Sends a POST and blocks until the response arrives. Safe on any thread, and does not need Unity's player
        /// loop, which is paused while a full-screen ad is showing. Returns true for a 2xx response.
        /// </summary>
        internal bool PostBlocking(string endpoint, string jsonBody)
        {
            string url = $"{_baseUrl}/{endpoint.TrimStart('/')}";

            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Headers["X-API-Key"] = _apiKey;
                request.Timeout = (int)(_timeout * 1000);
                request.ReadWriteTimeout = request.Timeout;

                byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonBody);
                request.ContentLength = bodyRaw.Length;
                using (Stream body = request.GetRequestStream())
                    body.Write(bodyRaw, 0, bodyRaw.Length);

                using (var response = (HttpWebResponse)request.GetResponse())
                    return (int)response.StatusCode >= 200 && (int)response.StatusCode < 300;
            }
            catch (WebException ex)
            {
                if (_debugLogs)
                    Debug.LogWarning($"[LvlUp] POST {url} failed off the main thread: {ex.Status} {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[LvlUp] POST {url} failed off the main thread: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Send a PUT request
        /// </summary>
        public IEnumerator Put<T>(string endpoint, object body, Action<ApiResponse<T>> callback)
        {
            string url = $"{_baseUrl}/{endpoint.TrimStart('/')}";
            // Use empty object {} if body is null, instead of "null" string
            string jsonBody = body == null ? "{}" : JsonConvert.SerializeObject(body);

            if (_debugLogs)
                Debug.Log($"[LvlUp] PUT {url}\nBody: {jsonBody}");

            using (UnityWebRequest request = new UnityWebRequest(url, "PUT"))
            {
                byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonBody);
                request.uploadHandler = new UploadHandlerRaw(bodyRaw);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.timeout = (int)_timeout;
                request.SetRequestHeader("X-API-Key", _apiKey);
                request.SetRequestHeader("Content-Type", "application/json");

                yield return request.SendWebRequest();

                var response = HandleResponse<T>(request);
                callback?.Invoke(response);
            }
        }

        /// <summary>
        /// Send a DELETE request
        /// </summary>
        public IEnumerator Delete(string endpoint, Action<ApiResponse> callback)
        {
            string url = $"{_baseUrl}/{endpoint.TrimStart('/')}";

            if (_debugLogs)
                Debug.Log($"[LvlUp] DELETE {url}");

            using (UnityWebRequest request = UnityWebRequest.Delete(url))
            {
                request.timeout = (int)_timeout;
                request.SetRequestHeader("X-API-Key", _apiKey);
                request.SetRequestHeader("Content-Type", "application/json");
                request.downloadHandler = new DownloadHandlerBuffer();

                yield return request.SendWebRequest();

                var response = HandleResponse(request);
                callback?.Invoke(response);
            }
        }

        /// <summary>
        /// Handle the response from UnityWebRequest
        /// </summary>
        private ApiResponse<T> HandleResponse<T>(UnityWebRequest request)
        {
            if (request.result == UnityWebRequest.Result.Success)
            {
                try
                {
                    string responseText = request.downloadHandler.text;
                    
                    if (_debugLogs)
                        Debug.Log($"[LvlUp] Response: {responseText}");

                    // Try to deserialize as ApiResponse<T> first
                    var response = JsonConvert.DeserializeObject<ApiResponse<T>>(responseText);
                    
                    // If response is null or data is null, try deserializing directly to T
                    if (response == null || response.data == null)
                    {
                        var directData = JsonConvert.DeserializeObject<T>(responseText);
                        
                        if (directData != null)
                        {
                            // Backend returned T directly, wrap it in ApiResponse
                            response = new ApiResponse<T>
                            {
                                success = true,
                                data = directData
                            };
                        }
                    }

                    return response ?? new ApiResponse<T>
                    {
                        success = false,
                        error = "Failed to deserialize response"
                    };
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[LvlUp] Failed to parse response: {ex.Message}");
                    return new ApiResponse<T>
                    {
                        success = false,
                        error = $"Failed to parse response: {ex.Message}"
                    };
                }
            }
            else
            {
                string errorMsg = $"Request failed: {request.error}";
                if (!string.IsNullOrEmpty(request.downloadHandler?.text))
                {
                    errorMsg += $" Response: {request.downloadHandler.text}";
                }

                // Check if this is a network connectivity issue (expected in offline mode)
                bool isNetworkError = IsNetworkError(request);
                
                if (isNetworkError)
                {
                    // Network errors are expected when offline - log as warning
                    if (_debugLogs)
                        Debug.LogWarning($"[LvlUp] {errorMsg}");
                }
                else
                {
                    // Server errors (4xx, 5xx) are unexpected - log as error
                    Debug.LogError($"[LvlUp] {errorMsg}");
                }
                
                return new ApiResponse<T>
                {
                    success = false,
                    error = errorMsg
                };
            }
        }

        /// <summary>
        /// Check if the error is a network connectivity issue (expected in offline mode)
        /// </summary>
        private bool IsNetworkError(UnityWebRequest request)
        {
            // Network connectivity errors
            if (request.result == UnityWebRequest.Result.ConnectionError)
                return true;

            // Check error message for common network issues
            string error = request.error?.ToLower() ?? "";
            
            return error.Contains("cannot resolve") ||
                   error.Contains("cannot connect") ||
                   error.Contains("connection") ||
                   error.Contains("host") ||
                   error.Contains("network") ||
                   error.Contains("timeout") ||
                   error.Contains("unreachable");
        }

        /// <summary>
        /// Handle simple response (non-generic)
        /// </summary>
        private ApiResponse HandleResponse(UnityWebRequest request)
        {
            if (request.result == UnityWebRequest.Result.Success)
            {
                try
                {
                    string responseText = request.downloadHandler.text;
                    
                    if (_debugLogs)
                        Debug.Log($"[LvlUp] Response: {responseText}");

                    var response = JsonConvert.DeserializeObject<ApiResponse>(responseText);
                    return response ?? new ApiResponse { success = true };
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[LvlUp] Failed to parse response: {ex.Message}");
                    return new ApiResponse
                    {
                        success = false,
                        error = $"Failed to parse response: {ex.Message}"
                    };
                }
            }
            else
            {
                string errorMsg = $"Request failed: {request.error}";
                if (!string.IsNullOrEmpty(request.downloadHandler?.text))
                {
                    errorMsg += $" Response: {request.downloadHandler.text}";
                }

                // Check if this is a network connectivity issue (expected in offline mode)
                bool isNetworkError = IsNetworkError(request);
                
                if (isNetworkError)
                {
                    // Network errors are expected when offline - log as warning
                    if (_debugLogs)
                        Debug.LogWarning($"[LvlUp] {errorMsg}");
                }
                else
                {
                    // Server errors (4xx, 5xx) are unexpected - log as error
                    Debug.LogError($"[LvlUp] {errorMsg}");
                }
                
                return new ApiResponse
                {
                    success = false,
                    error = errorMsg
                };
            }
        }
    }
}

