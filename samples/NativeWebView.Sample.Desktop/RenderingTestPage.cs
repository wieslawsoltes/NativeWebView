namespace NativeWebView.Sample.Desktop;

internal static class RenderingTestPage
{
    public const string Html = """
        <!doctype html>
        <meta charset="utf-8">
        <title>NativeWebView local video test</title>
        <style>
            body { margin: 0; padding: 16px; color: white; background: #101726; font: 16px system-ui; }
            button { margin-bottom: 12px; padding: 8px 16px; }
            video { display: block; width: 100%; max-height: 75vh; background: #15263d; }
        </style>
        <button id="play">Pause video</button>
        <video id="video" autoplay muted playsinline></video>
        <script>
            const video = document.querySelector("#video");
            const play = document.querySelector("#play");
            const canvas = document.createElement("canvas");
            canvas.width = 1280;
            canvas.height = 720;
            const context = canvas.getContext("2d");
            let frame = 0;
            function draw(time) {
                context.fillStyle = "#15263d";
                context.fillRect(0, 0, 1280, 720);
                context.fillStyle = "#61d5fa";
                context.fillRect((time % 2000) / 2000 * 1100, 0, 180, 720);
                context.fillStyle = "white";
                context.font = "32px monospace";
                context.fillText("Local video frame " + ++frame, 24, 680);
                requestAnimationFrame(draw);
            }
            requestAnimationFrame(draw);
            video.srcObject = canvas.captureStream(60);
            video.addEventListener("play", () => play.textContent = "Pause video");
            video.addEventListener("pause", () => play.textContent = "Play video");
            play.addEventListener("click", () => video.paused ? video.play() : video.pause());
        </script>
        """;
}
