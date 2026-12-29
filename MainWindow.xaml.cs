using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Threading;
using System.Threading.Tasks;
using Hardcodet.Wpf.TaskbarNotification;

namespace GenericDeepL
{
    public partial class MainWindow : Window
    {
        private readonly Settings _settings;
        private readonly GlobalHotKeyHook _hotKeyHook;
        private readonly TranslationService _translationService;
        private TaskbarIcon? _taskbarIcon;
        private bool _isExiting = false;
        private bool _isInitializing = true;
        // クリップボード監視の一時停止。パスワード等をコピーする前に手動で止めるための機能。
        // 一時的な措置なので設定には保存せず、起動時は常に監視ON。
        private bool _isMonitoringPaused = false;
        private System.Windows.Controls.MenuItem? _pauseMenuItem;
        // 実行中の翻訳。新しい要求が来たら古い方をキャンセルする。
        // 生成・参照・破棄はすべてUIスレッド上で行われるため排他は不要。
        private CancellationTokenSource? _translationCts;
        // 最小化アニメーション中に WindowState を変更する際の再入を防ぐフラグ
        private bool _isMinimizing = false;
        // 吸い込み時に縮小しきったときのスケール（0 は描画が破綻するため極小値にする）
        private const double CollapsedScale = 0.02;
        // ドロップシャドウの通常時の不透明度（XAML の WindowShadow と一致させる）
        private const double ShadowOpacity = 0.3;
        // 通常時の角丸半径（XAML の ShadowBorder/BorderOverlay と一致させる）
        private const double CornerRadiusValue = 8;
        // 直前のウィンドウ状態（最小化からの復元時のみアニメーションするために使う）
        private WindowState _previousState = WindowState.Normal;
        // 現在適用する角丸半径（最大化時は 0）
        private double _currentCornerRadius = CornerRadiusValue;
        // アニメーションの再生時間（スッと素早く消える/現れるように短めにする）
        private static readonly Duration MinimizeDuration = new Duration(TimeSpan.FromMilliseconds(200));
        private static readonly Duration RestoreDuration = new Duration(TimeSpan.FromMilliseconds(130));

        /// <param name="settings">
        /// App が起動時に読み込んだ設定。設定画面・翻訳処理とも同じインスタンスを共有するため、
        /// 設定画面で保存した内容は次の翻訳から即座に反映される。
        /// </param>
        public MainWindow(Settings settings)
        {
            _settings = settings;
            InitializeComponent();
            InitializeTargetLanguageSelection();
            ApplyTextFontSize();
            // スタートアップ登録の同期・修復は App.Application_Startup で済んでいるためここでは行わない
            _translationService = new TranslationService(_settings);
            _hotKeyHook = new GlobalHotKeyHook();
            _hotKeyHook.DoubleCtrlC += HotKeyHook_DoubleCtrlC;

            // システムトレイアイコンを設定
            SetupTaskbarIcon();

            // グローバルホットキーを開始
            _hotKeyHook.Start();
            _isInitializing = false;
        }

        private void SetupTaskbarIcon()
        {
            var iconStream = Application.GetResourceStream(
                new Uri("pack://application:,,,/assets/icon/GenericDeepL.ico"))?.Stream;

            // トレイは小アイコンのサイズ（表示倍率 100% で 16px、150% で 24px など）で表示される。
            // サイズを指定しないと大アイコン（32px 以上）が選ばれて Windows に縮小されるため、
            // .ico に用意したその倍率用の絵が使われるよう、小アイコンのサイズを明示して読み込む。
            var smallIconSize = new System.Drawing.Size(
                GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON));

            _taskbarIcon = new TaskbarIcon
            {
                Icon = iconStream != null
                    ? new System.Drawing.Icon(iconStream, smallIconSize)
                    : System.Drawing.SystemIcons.Application,
                Visibility = Visibility.Visible
            };
            UpdateTrayToolTip();

            var contextMenu = new System.Windows.Controls.ContextMenu();

            var showMenuItem = new System.Windows.Controls.MenuItem
            {
                Header = "ウィンドウを表示"
            };
            showMenuItem.Click += (s, e) => ShowWindow();
            contextMenu.Items.Add(showMenuItem);

            var settingsMenuItem = new System.Windows.Controls.MenuItem
            {
                Header = "設定"
            };
            settingsMenuItem.Click += SettingsMenuItem_Click;
            contextMenu.Items.Add(settingsMenuItem);

            contextMenu.Items.Add(new System.Windows.Controls.Separator());

            // クリップボードの内容は外部（Google）へ送信されるため、一時的に止められるようにする
            _pauseMenuItem = new System.Windows.Controls.MenuItem
            {
                Header = "クリップボード監視を一時停止",
                IsCheckable = true,
                IsChecked = _isMonitoringPaused
            };
            _pauseMenuItem.Click += PauseMenuItem_Click;
            contextMenu.Items.Add(_pauseMenuItem);

            contextMenu.Items.Add(new System.Windows.Controls.Separator());

            var exitMenuItem = new System.Windows.Controls.MenuItem
            {
                Header = "終了"
            };
            exitMenuItem.Click += ExitMenuItem_Click;
            contextMenu.Items.Add(exitMenuItem);

            _taskbarIcon.ContextMenu = contextMenu;
            _taskbarIcon.TrayMouseDoubleClick += (s, e) => ShowWindow();
        }

        private void PauseMenuItem_Click(object sender, RoutedEventArgs e)
        {
            _isMonitoringPaused = _pauseMenuItem?.IsChecked == true;
            UpdateTrayToolTip();
        }

        /// <summary>
        /// トレイアイコンのツールチップを現在の状態に合わせて更新する。
        /// </summary>
        private void UpdateTrayToolTip()
        {
            if (_taskbarIcon == null)
            {
                return;
            }

            _taskbarIcon.ToolTipText = _isMonitoringPaused
                ? "GenericDeepL - クリップボード監視を一時停止中"
                : "GenericDeepL - Ctrl+C を素早く2回で翻訳";
        }

        /// <summary>ウィンドウを表示して前面に出す。2つ目のインスタンス起動時にも呼ばれる。</summary>
        public void ShowWindow()
        {
            CancelMinimize();
            this.Show();
            this.WindowState = WindowState.Normal;
            AllowSetForeground();
            this.Activate();
            this.Topmost = true;
            this.Topmost = false;
            this.Focus();
        }

        /// <summary>
        /// Windows のフォアグラウンド制限を外し、直後の Activate が確実に効くようにする。
        /// </summary>
        /// <remarks>
        /// 他のアプリを操作中に Activate を呼んでも、直近の入力を受け取ったプロセスでなければ Windows に拒否される。
        /// その場合でも Topmost の切り替えで見た目だけは最前面に出るため、「手前にあるがアクティブではない」状態になる。
        /// このとき元のアプリはアクティブなままなので、クリックしても前面に出てこなくなる。
        /// 何も動かさないマウス入力を自分で送ると直近の入力元とみなされ、この制限を受けなくなる。
        /// </remarks>
        private static void AllowSetForeground()
        {
            var inputs = new[] { new INPUT { type = INPUT_MOUSE } };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        }

        private void InitializeTargetLanguageSelection()
        {
            switch (_settings.TargetLanguage)
            {
                case TargetLanguages.English:
                    TargetEnglishButton.IsChecked = true;
                    break;
                case TargetLanguages.Japanese:
                    TargetJapaneseButton.IsChecked = true;
                    break;
                default:
                    TargetAutoButton.IsChecked = true;
                    break;
            }
        }

        private void TargetLanguage_Checked(object sender, RoutedEventArgs e)
        {
            if (_isInitializing) return;
            if (sender == TargetEnglishButton)
                _settings.TargetLanguage = TargetLanguages.English;
            else if (sender == TargetJapaneseButton)
                _settings.TargetLanguage = TargetLanguages.Japanese;
            else
                _settings.TargetLanguage = TargetLanguages.Auto;
            _settings.Save();
        }

        private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            // ダブルクリックで最大化⇔元のサイズをトグルする
            if (e.ClickCount == 2)
            {
                ToggleMaximizeRestore();
                return;
            }

            // 通常状態のときのみドラッグ移動を許可する
            if (this.WindowState == WindowState.Normal)
            {
                DragMove();
            }
        }

        private void ToggleMaximizeRestore()
        {
            this.WindowState = this.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            AnimateMinimize();
        }

        /// <summary>
        /// ウィンドウをタスクバー方向へ縮小・フェードアウトさせて吸い込まれるように最小化する。
        /// </summary>
        private void AnimateMinimize()
        {
            // 既に最小化アニメーション中、または最小化済みなら何もしない
            if (_isMinimizing || this.WindowState == WindowState.Minimized)
            {
                return;
            }
            _isMinimizing = true;

            // 縮小中はシャドウが不自然に見えるため、アニメーション前に消しておく
            WindowShadow.Opacity = 0;

            // タスクバーの方向へ収束するように縮小中心を設定する
            UpdateScaleCenter();

            // 展開（EaseOut）をちょうど逆再生した動きになるように EaseIn にする。
            // EaseOut だと最初の数十ミリ秒でほぼ縮みきってしまい、パッと消えたように見える
            var easing = new CubicEase { EasingMode = EasingMode.EaseIn };
            var shrinkX = new DoubleAnimation(1.0, CollapsedScale, MinimizeDuration) { EasingFunction = easing };
            var shrinkY = new DoubleAnimation(1.0, CollapsedScale, MinimizeDuration) { EasingFunction = easing };
            var fadeOut = new DoubleAnimation(1.0, 0.0, MinimizeDuration) { EasingFunction = easing };

            fadeOut.Completed += (s, args) =>
            {
                // 途中で CancelMinimize された場合は最小化しない
                if (!_isMinimizing)
                {
                    return;
                }

                // アニメーション完了後に実際に最小化する
                this.WindowState = WindowState.Minimized;
                _isMinimizing = false;
            };

            RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, shrinkX);
            RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, shrinkY);
            this.BeginAnimation(Window.OpacityProperty, fadeOut);
        }

        /// <summary>
        /// 最小化アニメーションの途中なら取りやめて、元の表示に戻す。
        /// 途中でホットキーが押されたときに、表示した直後に最小化されてしまうのを防ぐ。
        /// </summary>
        private void CancelMinimize()
        {
            if (!_isMinimizing)
            {
                return;
            }
            _isMinimizing = false;

            RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            this.BeginAnimation(Window.OpacityProperty, null);
            RestoreShadow();
        }

        /// <summary>アニメーションのために消していた影を戻す（最大化時は影なしのまま）。</summary>
        private void RestoreShadow()
        {
            WindowShadow.Opacity = this.WindowState == WindowState.Maximized ? 0 : ShadowOpacity;
        }

        /// <summary>
        /// タスクバーから復元された際に、タスクバー方向から広がるように拡大・フェードインで表示する。
        /// </summary>
        private void AnimateRestore()
        {
            // 復元時もタスクバー方向を起点に拡大する
            UpdateScaleCenter();

            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            var growX = new DoubleAnimation(CollapsedScale, 1.0, RestoreDuration) { EasingFunction = easing };
            var growY = new DoubleAnimation(CollapsedScale, 1.0, RestoreDuration) { EasingFunction = easing };
            var fadeIn = new DoubleAnimation(0.0, 1.0, RestoreDuration) { EasingFunction = easing };

            // 展開アニメーションが終わってからシャドウを戻す
            fadeIn.Completed += (s, args) => RestoreShadow();

            RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, growX);
            RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, growY);
            this.BeginAnimation(Window.OpacityProperty, fadeIn);
        }

        /// <summary>
        /// ウィンドウがあるモニターのタスクバーの位置を推定し、その方向へ収束するように
        /// 縮小中心点（ウィンドウ内座標）を設定する。
        /// </summary>
        private void UpdateScaleCenter()
        {
            if (!TryGetMonitorInfo(new WindowInteropHelper(this).Handle, out var monitorInfo))
            {
                return;
            }

            RECT work = monitorInfo.rcWork;
            RECT screen = monitorInfo.rcMonitor;
            double centerX = (screen.Left + screen.Right) / 2.0;
            double centerY = (screen.Top + screen.Bottom) / 2.0;

            // 作業領域と画面サイズの差からタスクバーのある辺を判定し、画面上の収束先を決める
            Point target;
            if (work.Top > screen.Top)
            {
                // 上辺
                target = new Point(centerX, screen.Top);
            }
            else if (work.Left > screen.Left)
            {
                // 左辺
                target = new Point(screen.Left, centerY);
            }
            else if (work.Right < screen.Right)
            {
                // 右辺
                target = new Point(screen.Right, centerY);
            }
            else
            {
                // 下辺（既定）
                target = new Point(centerX, screen.Bottom);
            }

            // 画面座標（物理ピクセル）からウィンドウ左上を原点とした相対座標へ変換する
            var center = this.PointFromScreen(target);
            RootScale.CenterX = center.X;
            RootScale.CenterY = center.Y;
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            var current = this.WindowState;
            // 最小化から戻ったときだけ、タスクバーから広がる表示アニメーションを再生する
            // （影はアニメーション完了後に AnimateRestore 内で戻す）
            bool isRestoring = _previousState == WindowState.Minimized && !_isInitializing && !_isMinimizing;

            if (current == WindowState.Maximized)
            {
                // 最大化時は余白・角丸・影をなくして画面いっぱいに表示する
                ShadowBorder.Margin = new Thickness(0);
                ShadowBorder.CornerRadius = new CornerRadius(0);
                BorderOverlay.CornerRadius = new CornerRadius(0);
                WindowShadow.Opacity = 0;
                _currentCornerRadius = 0;
                UpdateContentClip();

                // 最小化アニメーションで透明・極小のままになっているため、最大化へ戻るときも必ず再生する
                if (isRestoring)
                {
                    AnimateRestore();
                }
            }
            else if (current == WindowState.Normal)
            {
                // 通常サイズに戻すときは余白・角丸を復元する
                ShadowBorder.Margin = new Thickness(12);
                ShadowBorder.CornerRadius = new CornerRadius(CornerRadiusValue);
                BorderOverlay.CornerRadius = new CornerRadius(CornerRadiusValue);
                _currentCornerRadius = CornerRadiusValue;
                UpdateContentClip();

                if (isRestoring)
                {
                    AnimateRestore();
                }
                else
                {
                    // 最大化からの復元など、それ以外は影をすぐに表示する
                    WindowShadow.Opacity = ShadowOpacity;
                }
            }

            _previousState = current;
        }

        private void ContentRoot_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateContentClip();
        }

        /// <summary>
        /// コンテンツを角丸の矩形でクリップし、子要素が角からはみ出さないようにする。
        /// </summary>
        private void UpdateContentClip()
        {
            if (ContentRoot.ActualWidth <= 0 || ContentRoot.ActualHeight <= 0)
            {
                return;
            }

            ContentRoot.Clip = new RectangleGeometry(
                new Rect(0, 0, ContentRoot.ActualWidth, ContentRoot.ActualHeight),
                _currentCornerRadius, _currentCornerRadius);
        }

        private async void HotKeyHook_DoubleCtrlC(object? sender, EventArgs e)
        {
            try
            {
                // 一時停止中はクリップボードに触れず、外部へも一切送信しない
                if (_isMonitoringPaused)
                {
                    return;
                }

                var clipboardText = TryGetClipboardText();
                if (string.IsNullOrWhiteSpace(clipboardText))
                {
                    return;
                }

                ShowWindow();
                OriginalTextBox.Text = clipboardText;
                await RunTranslationAsync(clipboardText);
            }
            catch (Exception ex)
            {
                TranslatingIndicator.Visibility = Visibility.Collapsed;
                TranslationTextBox.Text = $"エラー: {ex.Message}";
            }
        }

        /// <summary>
        /// クリップボードからテキストを取得する。取得できない場合は null。
        /// </summary>
        /// <remarks>
        /// クリップボードは他プロセスにロックされることがあり、その間の取得は例外になる。
        /// 短い間隔で数回リトライする。
        /// </remarks>
        private static string? TryGetClipboardText()
        {
            const int maxAttempts = 3;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    return System.Windows.Clipboard.ContainsText()
                        ? System.Windows.Clipboard.GetText()
                        : null;
                }
                catch (Exception)
                {
                    if (attempt == maxAttempts - 1)
                    {
                        return null;
                    }
                    System.Threading.Thread.Sleep(50);
                }
            }
            return null;
        }

        /// <summary>
        /// 翻訳を実行して結果を表示する。外部送信の前に文字数のしきい値チェックを行う。
        /// </summary>
        private async Task RunTranslationAsync(string text)
        {
            // クリップボードの内容は外部（Google）へ送信される。想定外に長い文章を
            // 気づかず送ってしまわないよう、しきい値を超えたときだけ確認をはさむ。
            if (text.Length > _settings.ConfirmThresholdLength && !ConfirmLargeTextSend(text.Length))
            {
                TranslationTextBox.Text = "送信をキャンセルしました。";
                return;
            }

            // 直前の翻訳がまだ走っていればキャンセルする。連続で実行したときに、
            // 古い要求の結果が後から返ってきて新しい結果を上書きするのを防ぐ。
            _translationCts?.Cancel();

            var cts = new CancellationTokenSource();
            _translationCts = cts;

            try
            {
                TranslateButton.IsEnabled = false;
                TranslationTextBox.Text = "";
                TranslatingIndicator.Visibility = Visibility.Visible;

                var translation = await _translationService.TranslateAsync(text, cts.Token);

                TranslationTextBox.Text = translation;
            }
            catch (OperationCanceledException)
            {
                // より新しい翻訳要求に差し替えられた。表示はそちらが行うので何もしない。
            }
            catch (Exception ex)
            {
                TranslationTextBox.Text = $"エラー: {ex.Message}";
            }
            finally
            {
                // 自分が最新の要求のときだけUIを元に戻す。
                // 古い要求が新しい要求の進行中表示を消してしまわないようにするため。
                if (ReferenceEquals(_translationCts, cts))
                {
                    TranslatingIndicator.Visibility = Visibility.Collapsed;
                    TranslateButton.IsEnabled = true;
                    _translationCts = null;
                }
                cts.Dispose();
            }
        }

        /// <summary>
        /// しきい値を超える長さのテキストを送信してよいかユーザーに確認する。
        /// </summary>
        private bool ConfirmLargeTextSend(int length)
        {
            var answer = MessageBox.Show(
                $"文字数がしきい値を超えています。このまま Google へ送信して翻訳しますか？{Environment.NewLine}{Environment.NewLine}" +
                $"文字数　: {length:N0}{Environment.NewLine}" +
                $"しきい値: {_settings.ConfirmThresholdLength:N0}{Environment.NewLine}{Environment.NewLine}" +
                "しきい値は設定画面から変更できます。",
                "送信の確認",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question);

            return answer == MessageBoxResult.OK;
        }

        private async void TranslateButton_Click(object sender, RoutedEventArgs e)
        {
            var text = OriginalTextBox.Text;
            if (string.IsNullOrWhiteSpace(text))
                return;

            await RunTranslationAsync(text);
        }

        private void SettingsMenuItem_Click(object sender, RoutedEventArgs e)
        {
            // Settings は TranslationService と同じインスタンスを共有しているため、
            // 翻訳に関わる設定は再初期化しなくても次の翻訳から反映される。
            // 文字サイズは画面の部品に直接設定しているので、保存後に適用し直す
            if (new SettingsWindow(_settings).ShowDialog() == true)
            {
                ApplyTextFontSize();
            }
        }

        /// <summary>設定の文字サイズを、原文・翻訳結果の欄に反映する。</summary>
        private void ApplyTextFontSize()
        {
            OriginalTextBox.FontSize = _settings.TextFontSize;
            TranslationTextBox.FontSize = _settings.TextFontSize;
        }

        private void ExitMenuItem_Click(object sender, RoutedEventArgs e)
        {
            _isExiting = true;
            _hotKeyHook.Stop();
            _taskbarIcon?.Dispose();
            Application.Current.Shutdown();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // メニューバーから終了する場合は、アプリを完全に終了
            if (_isExiting)
            {
                return; // キャンセルしないので、ウィンドウが閉じられてアプリが終了する
            }
            
            // ×ボタンから閉じる場合は、非表示にするだけ
            e.Cancel = true; // ウィンドウを閉じるのをキャンセル
            this.Hide(); // 代わりに非表示にする
        }

        protected override void OnClosed(EventArgs e)
        {
            _hotKeyHook.Stop();
            _taskbarIcon?.Dispose();
            base.OnClosed(e);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            // WindowStyle=None + AllowsTransparency では最大化時にタスクバーを覆ってしまうため、
            // WM_GETMINMAXINFO を処理して作業領域内に収める
            var handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(handle)?.AddHook(WindowProc);
        }

        private static IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_GETMINMAXINFO = 0x0024;
            if (msg == WM_GETMINMAXINFO)
            {
                WmGetMinMaxInfo(hwnd, lParam);
                handled = true;
            }
            return IntPtr.Zero;
        }

        /// <summary>
        /// 最大化サイズ・位置をモニターの作業領域（タスクバーを除いた領域）に制限する。
        /// </summary>
        private static void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);

            if (TryGetMonitorInfo(hwnd, out var monitorInfo))
            {
                RECT work = monitorInfo.rcWork;
                RECT screen = monitorInfo.rcMonitor;
                mmi.ptMaxPosition.X = Math.Abs(work.Left - screen.Left);
                mmi.ptMaxPosition.Y = Math.Abs(work.Top - screen.Top);
                mmi.ptMaxSize.X = Math.Abs(work.Right - work.Left);
                mmi.ptMaxSize.Y = Math.Abs(work.Bottom - work.Top);
            }

            Marshal.StructureToPtr(mmi, lParam, true);
        }

        /// <summary>
        /// ウィンドウがあるモニター（画面外なら最も近いモニター）の情報を取得する。
        /// </summary>
        private static bool TryGetMonitorInfo(IntPtr hwnd, out MONITORINFO monitorInfo)
        {
            monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref monitorInfo);
        }

        private const int SM_CXSMICON = 49;
        private const int SM_CYSMICON = 50;
        private const int MONITOR_DEFAULTTONEAREST = 0x00000002;
        private const uint INPUT_MOUSE = 0;

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr handle, int flags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        // 本来は MOUSEINPUT / KEYBDINPUT / HARDWAREINPUT の共用体だが、使うのはマウスだけで、
        // 最大のメンバーも MOUSEINPUT のため、これだけを定義してもサイズは一致する
        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public MOUSEINPUT mi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }
    }
}
