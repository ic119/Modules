using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Incheol.Threading
{
    /// <summary>
    /// 파일 읽기와 파싱을 백그라운드 스레드에서 처리하고, 결과 콜백만 MainThreadQueue를 통해 메인 스레드에서 실행하는 유틸.
    /// 흐름: [백그라운드] 파일 읽기 → 파싱 → MainThreadQueue.Enqueue(콜백) → [메인] 프레임 예산 안에서 콜백 실행.
    /// 주의: 백그라운드(읽기/파서 함수)에서는 Unity API(GameObject, Application.* 등)를 호출할 수 없다.
    ///       경로는 메인 스레드에서 미리 계산해서 넘기고, 파서는 순수 데이터(POCO, 구조체 등)만 만들어야 한다.
    ///       Android의 StreamingAssets처럼 File API로 읽을 수 없는 경로는 지원하지 않는다.
    /// WebGL(플레이어 빌드): 스레드를 쓸 수 없으므로 읽기+파싱을 백그라운드가 아닌 메인 스레드의 MainThreadQueue에서 실행한다.
    ///       즉 호출 구조와 콜백 순서는 같지만 읽기/파싱 자체는 프레임 시간을 쓴다(무거운 작업은 여전히 프레임을 끊을 수 있다).
    ///       또한 WebGL의 StreamingAssets는 File API로 읽을 수 없으므로 UnityWebRequest로 읽어야 한다.
    /// </summary>
    public static class AsyncLoadProcessor
    {
        #region Method
        /// <summary>
        /// _path의 파일을 바이트로 읽어 _parser로 파싱한 뒤, 메인 스레드에서 _onComplete를 호출한다.
        /// 실패하면 _onError가 메인 스레드에서 호출된다. 취소되면 어느 콜백도 호출되지 않는다.
        /// </summary>
        public static Task LoadAsync<T>(
            string _path,
            Func<byte[], T> _parser,
            Action<T> _onComplete,
            Action<Exception> _onError = null,
            CancellationToken _token = default)
        {
            if (string.IsNullOrEmpty(_path) || _parser == null)
            {
                ReportError(new ArgumentException("경로 또는 파서가 비어 있습니다."), _onError, _token);
                return Task.CompletedTask;
            }

            return Execute(() =>
            {
                byte[] bytes = File.ReadAllBytes(_path);

                _token.ThrowIfCancellationRequested();
                return _parser(bytes);
            }, _onComplete, _onError, _token);
        }

        /// <summary>
        /// 텍스트(UTF-8) 파일을 읽어 문자열 파서로 처리하는 편의 오버로드. JSON/CSV 파싱에 사용한다.
        /// UTF-8 BOM(EF BB BF)이 있으면 제거한 뒤 파서에 넘긴다. BOM이 남으면 JsonUtility 같은 파서가 실패할 수 있다.
        /// </summary>
        public static Task LoadTextAsync<T>(
            string _path,
            Func<string, T> _parser,
            Action<T> _onComplete,
            Action<Exception> _onError = null,
            CancellationToken _token = default)
        {
            if (_parser == null)
            {
                ReportError(new ArgumentNullException(nameof(_parser)), _onError, _token);
                return Task.CompletedTask;
            }

            return LoadAsync<T>(_path, bytes => _parser(DecodeUtf8(bytes)), _onComplete, _onError, _token);
        }

        /// <summary>이미 메모리에 있는 데이터(예: 수신한 패킷)를 백그라운드에서 파싱하고 결과만 메인 스레드로 넘긴다.</summary>
        public static Task ParseAsync<TIn, TOut>(
            TIn _input,
            Func<TIn, TOut> _parser,
            Action<TOut> _onComplete,
            Action<Exception> _onError = null,
            CancellationToken _token = default)
        {
            if (_parser == null)
            {
                ReportError(new ArgumentNullException(nameof(_parser)), _onError, _token);
                return Task.CompletedTask;
            }

            return Execute(() => _parser(_input), _onComplete, _onError, _token);
        }

        /// <summary>UTF-8 바이트를 문자열로 바꾼다. 선두의 BOM(EF BB BF)은 건너뛴다.</summary>
        private static string DecodeUtf8(byte[] _bytes)
        {
            int offset = _bytes.Length >= 3 && _bytes[0] == 0xEF && _bytes[1] == 0xBB && _bytes[2] == 0xBF ? 3 : 0;
            return Encoding.UTF8.GetString(_bytes, offset, _bytes.Length - offset);
        }

        /// <summary>
        /// _produce를 백그라운드(WebGL은 메인 스레드의 큐)에서 실행하고, 결과를 _onComplete로 메인 스레드에 전달하는 공통 경로.
        /// 취소되면 어느 콜백도 호출하지 않고, 예외는 _onError(없으면 로그)로 보고한다.
        /// </summary>
        private static Task Execute<T>(Func<T> _produce, Action<T> _onComplete, Action<Exception> _onError, CancellationToken _token)
        {
            void Work()
            {
                try
                {
                    _token.ThrowIfCancellationRequested();
                    T result = _produce();

                    // 취소 후에는 콜백을 호출하지 않는다.
                    if (_token.IsCancellationRequested || _onComplete == null)
                    {
                        return;
                    }

                    MainThreadQueue.Enqueue(() =>
                    {
                        if (!_token.IsCancellationRequested)
                        {
                            _onComplete(result);
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    // 취소는 오류가 아니므로 조용히 종료한다.
                }
                catch (Exception e)
                {
                    ReportError(e, _onError, _token);
                }
            }

#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL은 스레드풀이 없어 Task.Run을 쓸 수 없다. 읽기+파싱도 메인 스레드의 큐 작업으로 실행한다.
            TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>();

            MainThreadQueue.Enqueue(() =>
            {
                try
                {
                    Work();
                }
                finally
                {
                    completion.TrySetResult(true);
                }
            });

            return completion.Task;
#else
            return Task.Run(Work, _token);
#endif
        }

        private static void ReportError(Exception _exception, Action<Exception> _onError, CancellationToken _token)
        {
            if (_onError == null)
            {
                // 콜백이 없으면 예외가 조용히 사라지지 않도록 메인 스레드에서 로그를 남긴다.
                MainThreadQueue.Enqueue(() =>
                    UnityEngine.Debug.LogError($"[AsyncLoadProcessor] 비동기 로딩/파싱 실패: {_exception}"));
                return;
            }

            MainThreadQueue.Enqueue(() =>
            {
                if (!_token.IsCancellationRequested)
                {
                    _onError(_exception);
                }
            });
        }
        #endregion
    }
}
