using System;
using Beatmap.Animations;
using Beatmap.Base.Customs;
using SimpleJSON;
using TracksRs;

namespace Tests.Editor
{
    // A track on the tracks-rs engine with hand-made events, for tests of timeline rules without loading a map.
    internal sealed class EngineTimelineFixture : IDisposable
    {
        private readonly string trackName = "engine-test-" + Guid.NewGuid().ToString("N");

        internal EngineTrack Track => TracksEngine.GetTrack(trackName);

        // `points` is the property's JSON value; null makes a null request.
        internal BaseCustomEvent Add(string type, string key, string points, float start, float duration = 0f,
            int repeat = 0)
        {
            var data = new JSONObject();
            data[key] = points == null ? JSONNull.CreateOrGet() : JSON.Parse(points);
            // Setting Data parses duration and repeat from it, so set them after.
            var ev = new BaseCustomEvent { JsonTime = start, Type = type, Data = data };
            ev.DataDuration = duration;
            ev.DataRepeat = repeat;
            TracksEngine.AddTrackEvent(ev, trackName);
            return ev;
        }

        internal BaseCustomEvent AnimateTrack(string key, string points, float start, float duration = 0f,
            int repeat = 0) =>
            Add(TracksEngine.AnimateTrackType, key, points, start, duration, repeat);

        internal BaseCustomEvent AssignPath(string key, string points, float start, float duration = 0f) =>
            Add(TracksEngine.AssignPathAnimationType, key, points, start, duration);

        internal void Remove(BaseCustomEvent ev) => TracksEngine.RemoveTrackEvent(ev, trackName);

        internal AnimateProperty<T> Value<T>(PropertyNames name, T @default, Action<T> setter = null)
            where T : struct =>
            new TrackValueProperty<T>(Track, name, @default) { Setter = setter };

        internal AnimateProperty<T> Path<T>(PropertyNames name, float timeBegin, float timeEnd, T @default)
            where T : struct =>
            new TrackPathProperty<T>(Track, name, timeBegin, timeEnd, @default);

        public void Dispose() => TracksEngine.ResetForMapLoad();
    }
}
