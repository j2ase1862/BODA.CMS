using BODA.CMS.Collector;
using Xunit;

namespace BODA.CMS.Tests
{
    /// <summary>Collector:Cbm 설정 — 작업 사이클 기반 기준선 학습창 계산.</summary>
    public class CbmSettingsTests
    {
        [Fact]
        public void 기본값은_60초다()
        {
            Assert.Equal(60, new CbmSettings().EffectiveLearningSeconds());
        }

        [Fact]
        public void 사이클을_설정하면_사이클_곱하기_횟수가_학습창이_된다()
        {
            var s = new CbmSettings { CycleSeconds = 45, CyclesToLearn = 3 };
            Assert.Equal(135, s.EffectiveLearningSeconds());
        }

        [Fact]
        public void 사이클이_정수가_아니면_올림한다()
        {
            var s = new CbmSettings { CycleSeconds = 20.5, CyclesToLearn = 3 };
            Assert.Equal(62, s.EffectiveLearningSeconds()); // ceil(61.5)
        }

        [Fact]
        public void 학습창_직접_지정이_사이클_계산보다_우선한다()
        {
            var s = new CbmSettings { CycleSeconds = 45, CyclesToLearn = 3, LearningSeconds = 300 };
            Assert.Equal(300, s.EffectiveLearningSeconds());
        }

        [Fact]
        public void 하한은_30초다_기준선이_무의미하게_짧아지지_않게()
        {
            Assert.Equal(30, new CbmSettings { LearningSeconds = 5 }.EffectiveLearningSeconds());
            Assert.Equal(30, new CbmSettings { CycleSeconds = 5, CyclesToLearn = 1 }.EffectiveLearningSeconds());
        }

        [Fact]
        public void 사이클_횟수가_0이하면_1로_취급한다()
        {
            var s = new CbmSettings { CycleSeconds = 50, CyclesToLearn = 0 };
            Assert.Equal(50, s.EffectiveLearningSeconds());
        }

        [Fact]
        public void 온도_임계_설정은_CbmOptions에_반영된다()
        {
            var s = new CbmSettings { TemperatureWarnCelsius = 50, TemperatureAlarmCelsius = 65 };
            Assert.Equal(50, s.ToCbmOptions().TemperatureWarnC);
            Assert.Equal(65, s.ToCbmOptions().TemperatureAlarmC);

            // 미설정이면 엔진 기본 유지.
            Assert.Equal(60, new CbmSettings().ToCbmOptions().TemperatureWarnC);
            Assert.Equal(75, new CbmSettings().ToCbmOptions().TemperatureAlarmC);
        }

        [Fact]
        public void 신호별_시그마_하한_설정은_지정한_신호만_덮어쓴다()
        {
            var s = new CbmSettings
            {
                SignalMinStd = new() { ["전류A"] = 0.25, ["외란Nm"] = 0, ["새신호"] = 2.0 },
            };
            var o = s.ToCbmOptions();
            Assert.Equal(0.25, o.SignalMinStd["전류A"]);
            Assert.Equal(1.0, o.SignalMinStd["외란Nm"]);   // 0 이하는 무시 — 기본 유지
            Assert.Equal(2.0, o.SignalMinStd["새신호"]);
            Assert.Equal(0.5, o.SignalMinStd["토크Nm"]);   // 미지정은 기본 유지

            Assert.Same(BODA.CMS.Analytics.CbmOptions.DefaultSignalMinStd, new CbmSettings().ToCbmOptions().SignalMinStd);
        }

        [Fact]
        public void ML_디바운스_설정은_MlOptions에_반영된다()
        {
            Assert.Equal(15, new CbmSettings().ToMlOptions().Debounce);
            Assert.Equal(30, new CbmSettings { MlDebounce = 30 }.ToMlOptions().Debounce);
            Assert.Equal(1, new CbmSettings { MlDebounce = 0 }.ToMlOptions().Debounce);
        }

        [Fact]
        public void CbmOptions_로_변환하면_학습_집계수에_반영된다()
        {
            var s = new CbmSettings { CycleSeconds = 60, CyclesToLearn = 3 };
            Assert.Equal(180, s.ToCbmOptions().LearningAggregates);
        }
    }
}
