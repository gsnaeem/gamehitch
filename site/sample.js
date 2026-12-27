const strip = document.getElementById("strip");
const frames = Array.from(strip.children);
const lengths = frames.map(frame => Number(frame.style.getPropertyValue("--ms")));
let duration = 0;
const ends = lengths.map(ms => duration += ms);
const hitch = lengths.indexOf(Math.max(...lengths));
const seek = document.getElementById("seek");
const playback = document.getElementById("playback");
const readout = document.querySelector("#play output");
const reducedMotion = matchMedia("(prefers-reduced-motion: reduce)");
let current = -1;
let request;
let pausedAt = 0;

function show(time) {
  seek.value = time;
  strip.style.setProperty("--cursor", `${time / duration * 100}%`);
  const index = ends.findIndex(end => end > time);
  const next = index < 0 ? frames.length - 1 : index;
  if (next === current) return;
  frames[current]?.classList.remove("selected");
  current = next;
  frames[current].classList.add("selected");
  readout.value = `Frame ${current + 1} of ${frames.length}: ${lengths[current]} ms`;
  seek.setAttribute("aria-valuetext", readout.value);
}

function pause(time) {
  cancelAnimationFrame(request);
  request = undefined;
  pausedAt = time >= duration ? 0 : time;
  playback.classList.remove("playing");
  playback.textContent = reducedMotion.matches ? "Next frame" : pausedAt ? "Resume" : "Play 10\u00d7 slower";
}

function choose(index) {
  const time = ends[index] - lengths[index] / 2;
  pause(time);
  show(time);
}

function reset() {
  pause(0);
  show(ends[hitch] - lengths[hitch] / 2);
}

playback.addEventListener("click", () => {
  if (reducedMotion.matches) {
    choose((current + 1) % frames.length);
    return;
  }
  if (request !== undefined) {
    pause(seek.valueAsNumber);
    return;
  }
  const start = performance.now() - pausedAt * 10;
  playback.classList.add("playing");
  playback.textContent = "Pause";
  function tick(now) {
    const time = Math.max(0, (now - start) / 10);
    if (time >= duration) {
      reset();
      return;
    }
    show(time);
    request = requestAnimationFrame(tick);
  }
  request = requestAnimationFrame(tick);
});

// The pointer moves in milliseconds, but a key press steps by one whole frame.
seek.addEventListener("input", () => {
  pause(seek.valueAsNumber);
  show(seek.valueAsNumber);
});
seek.addEventListener("keydown", event => {
  const positions = {
    ArrowLeft: current - 1, ArrowDown: current - 1, ArrowRight: current + 1, ArrowUp: current + 1,
    Home: 0, End: frames.length - 1
  };
  if (!Object.hasOwn(positions, event.key)) return;
  event.preventDefault();
  choose(Math.max(0, Math.min(positions[event.key], frames.length - 1)));
});
document.getElementById("reset").addEventListener("click", reset);
reducedMotion.addEventListener("change", reset);
seek.max = duration;
reset();
seek.hidden = false;
document.getElementById("play").hidden = false;
