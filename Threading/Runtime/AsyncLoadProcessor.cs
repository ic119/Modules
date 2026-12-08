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

            return Task.Run(() =>
            {
                try
                {
                    _token.ThrowIfCancellationRequested();
                    byte[] bytes = File.ReadAllBytes(_path);

                    _token.ThrowIfCancellationRequested();
                    T result = _parser(bytes);

                    // 취소 후에는 콜백을 호출하지 않는다.
                    if (_token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (_onComplete != null)
                    {
                        MainThreadQueue.Enqueue(() =>
                        {
                            if (!_token.IsCancellationRequested)
                            {
                                _onComplete(result);
                            }
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    // 취소는 오류가 아니므로 조용히 종료한다.
                }
                catch (Exception e)
                {
                    ReportError(e, _onError, _token);
                }
            }, _token);
        }

        /// <summary>텍스트(UTF-8) 파일을 읽어 문자열 파서로 처리하는 편의 오버로드. JSON/CSV 파싱에 사용한다.</summary>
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

            return LoadAsync<T>(_path, bytes => _parser(Encoding.UTF8.GetString(bytes)), _onComplete, _onError, _token);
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

            return Task.Run(() =>
            {
                try
                {
                    _token.ThrowIfCancellationRequested();
                    TOut result = _parser(_input);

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
                }
                catch (Exception e)
                {
                    ReportError(e, _onError, _token);
                }
            }, _token);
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
