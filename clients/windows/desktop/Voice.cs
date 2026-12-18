using System;
using System.Collections.Generic;
using System.Speech.Recognition;
using System.Windows.Threading;

namespace Freefall.Desktop
{
    // Windows desktop speech recognition. Only a deliberate hold opens the
    // microphone; a transcript is a draft, never permission to run a task.
    sealed class Voice : IDisposable
    {
        readonly Dispatcher dispatcher;
        readonly DispatcherTimer limit = new DispatcherTimer();
        readonly Action<string> finished;
        readonly List<string> words = new List<string>();
        SpeechRecognitionEngine engine;
        bool ending;
        public bool Active { get { return engine != null; } }

        public Voice(Dispatcher ui, Action<string> finish)
        {
            dispatcher = ui;
            finished = finish;
            limit.Tick += delegate { if (ending) Finish(); else Release(); };
        }

        public void Start()
        {
            if (Active) return;
            var installed = SpeechRecognitionEngine.InstalledRecognizers();
            if (installed.Count == 0) throw new InvalidOperationException("Install Windows speech recognition first.");
            words.Clear();
            ending = false;
            var recognizer = new SpeechRecognitionEngine(installed[0]);
            engine = recognizer;
            try
            {
                recognizer.LoadGrammar(new DictationGrammar());
                recognizer.SpeechRecognized += delegate(object sender, SpeechRecognizedEventArgs args) {
                    string word = args.Result.Text;
                    dispatcher.BeginInvoke(new Action(() => { if (engine == recognizer) words.Add(word); }));
                };
                recognizer.RecognizeCompleted += delegate {
                    dispatcher.BeginInvoke(new Action(() => { if (engine == recognizer) Finish(); }));
                };
                recognizer.SetInputToDefaultAudioDevice();
                recognizer.RecognizeAsync(RecognizeMode.Multiple);
                limit.Interval = TimeSpan.FromSeconds(25);
                limit.Start();
            }
            catch { Dispose(); throw; }
        }

        public void Release()
        {
            if (!Active || ending) return;
            ending = true;
            limit.Stop();
            limit.Interval = TimeSpan.FromSeconds(3);
            limit.Start();
            try { engine.RecognizeAsyncStop(); }
            catch (InvalidOperationException) { Finish(); }
        }

        void Finish()
        {
            string result = string.Join(" ", words);
            Dispose();
            finished(result.Trim());
        }

        public void Dispose()
        {
            limit.Stop();
            var current = engine;
            engine = null;
            if (current != null) current.Dispose();
            words.Clear();
        }
    }
}
