# Spike T0.10: go2rtc and a browser

Results and decision: [ADR-004](../../../Architecture/decisions/ADR-004-media-gateway-go2rtc.md).

```
tools/ci/fetch-media.sh linux-amd64 /tmp/media
node tools/spikes/VideoGateway/measure.cjs /tmp/media [rtsp://a-real-camera] [browser channel, e.g. chrome]
```

**For a development machine only**: it opens fixed ports (one of them, 38555, on every interface), has no password and lets go2rtc start programs.

It needs Playwright. Without a camera, a second go2rtc gives a test picture in H.264 and H.265 by RTSP. It prints, for WebRTC and for MSE, whether the browser
shows the picture, and what is left of a viewer after each way to end it. It takes about a minute.
