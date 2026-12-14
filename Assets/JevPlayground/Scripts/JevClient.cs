using System;
using System.Collections;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace JevPlayground
{
    /// <summary>
    /// Minimal client for TypeSafe's POST /v1/systemone endpoint.
    /// The API key is read from the TYPESAFE_API_KEY environment variable, or from
    /// UserSettings/TypeSafeApiKey.txt in the project folder (UserSettings is gitignored).
    /// </summary>
    public class JevClient
    {
        public const string Endpoint = "https://api.typesafe.ai/v1/systemone";
        public const string KeyFileRelativePath = "UserSettings/TypeSafeApiKey.txt";

        public struct Result
        {
            public bool ok;
            public long status;
            public string error;
            public JObject answers;
            public int inputTokens;
            public int outputTokens;
            public float latencySeconds;
        }

        readonly string model;
        readonly int timeoutSeconds;
        string apiKey;

        public JevClient(string model = "jev-latest", int timeoutSeconds = 5)
        {
            this.model = model;
            this.timeoutSeconds = timeoutSeconds;
            apiKey = LoadApiKey();
        }

        public bool HasKey => !string.IsNullOrEmpty(apiKey);

        public void ReloadKey() => apiKey = LoadApiKey();

        static string LoadApiKey()
        {
            string key = Environment.GetEnvironmentVariable("TYPESAFE_API_KEY");
            if (!string.IsNullOrWhiteSpace(key)) return key.Trim();

            string path = Path.Combine(Path.GetDirectoryName(Application.dataPath) ?? "", KeyFileRelativePath);
            if (File.Exists(path))
            {
                key = File.ReadAllText(path).Trim();
                if (key.Length > 0) return key;
            }
            return null;
        }

        public IEnumerator Evaluate(JToken state, JObject questions, Action<Result> onDone)
        {
            if (!HasKey)
            {
                onDone(new Result { ok = false, error = $"No API key. Set TYPESAFE_API_KEY or create {KeyFileRelativePath}." });
                yield break;
            }

            var body = new JObject
            {
                ["state"] = state,
                ["model"] = model,
                ["questions"] = questions,
            };

            using var request = new UnityWebRequest(Endpoint, UnityWebRequest.kHttpVerbPOST);
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body.ToString(Newtonsoft.Json.Formatting.None)));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Authorization", "Bearer " + apiKey);
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = timeoutSeconds;

            float start = Time.realtimeSinceStartup;
            yield return request.SendWebRequest();
            float latency = Time.realtimeSinceStartup - start;

            var result = new Result { status = request.responseCode, latencySeconds = latency };
            string text = request.downloadHandler?.text;

            if (request.result != UnityWebRequest.Result.Success)
            {
                result.error = $"{request.responseCode} {request.error}: {Truncate(text, 300)}";
                onDone(result);
                yield break;
            }

            try
            {
                var json = JObject.Parse(text);
                result.answers = (JObject)json["answers"];
                result.inputTokens = json["usage"]?["input_tokens"]?.Value<int>() ?? 0;
                result.outputTokens = json["usage"]?["output_tokens"]?.Value<int>() ?? 0;
                result.ok = result.answers != null;
                if (!result.ok) result.error = "Response had no answers: " + Truncate(text, 300);
            }
            catch (Exception e)
            {
                result.error = "Could not parse response: " + e.Message;
            }
            onDone(result);
        }

        static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
