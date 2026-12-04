import { afterEach, describe, expect, it, vi } from "vitest";
import { CLIP_MAX_BYTES, clipSeconds, clipTooLong, sortGallery } from "./gallery";

const file = (name: string, type: string, size = 10) =>
  new File([new Uint8Array(size)], name, { type });

const photo = (name: string) => file(name, "image/jpeg");
const video = (name: string, size = 10) => file(name, "video/mp4", size);

describe("sortGallery", () => {
  it("parts what she picked into photos and a clip, in the order she picked them", () => {
    const picked = sortGallery([photo("a"), video("v"), photo("b")], { room: 4, hasClip: false });
    expect(picked.photos.map((p) => p.name)).toEqual(["a", "b"]);
    expect(picked.clip?.name).toBe("v");
    expect(picked.problem).toBeNull();
  });

  it("keeps only as many photos as there is room for", () => {
    const picked = sortGallery([photo("a"), photo("b"), photo("c")], { room: 2, hasClip: false });
    expect(picked.photos.map((p) => p.name)).toEqual(["a", "b"]);
  });

  it("takes one clip, and says so when she picked more", () => {
    const picked = sortGallery([video("first"), video("second")], { room: 4, hasClip: false });
    expect(picked.clip?.name).toBe("first");
    expect(picked.problem).toBe("oneClip");
  });

  it("takes no clip beside the one already there, and says so", () => {
    const picked = sortGallery([photo("a"), video("v")], { room: 4, hasClip: true });
    expect(picked.clip).toBeNull();
    expect(picked.photos.map((p) => p.name)).toEqual(["a"]);
    expect(picked.problem).toBe("oneClip");
  });

  it("refuses a clip heavier than the server takes before it is sent", () => {
    const picked = sortGallery([video("huge", CLIP_MAX_BYTES + 1)], { room: 4, hasClip: false });
    expect(picked.clip).toBeNull();
    expect(picked.problem).toBe("clipTooLarge");
  });

  it("ignores a file that is neither a picture nor a video", () => {
    const picked = sortGallery([file("notes.txt", "text/plain"), photo("a")], { room: 4, hasClip: false });
    expect(picked.photos.map((p) => p.name)).toEqual(["a"]);
    expect(picked.clip).toBeNull();
    expect(picked.problem).toBeNull();
  });

  it("takes no clip where clips are not asked for", () => {
    const picked = sortGallery([video("v"), photo("a")], { room: 1, hasClip: false, clips: false });
    expect(picked.clip).toBeNull();
    expect(picked.photos.map((p) => p.name)).toEqual(["a"]);
  });
});

describe("clipTooLong", () => {
  // The server cuts the few frames a phone runs over by and refuses anything longer.
  it("lets a clip of twenty seconds and a few frames through", () => {
    expect(clipTooLong(20.4)).toBe(false);
  });

  it("refuses one the server would refuse", () => {
    expect(clipTooLong(21)).toBe(true);
  });

  it("lets a clip whose length the phone did not say through, for the server to judge", () => {
    expect(clipTooLong(null)).toBe(false);
  });
});

describe("clipSeconds", () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  // A video element as a browser makes one, which fires what the test says and nothing else.
  function browserWhose(video: Record<string, unknown>) {
    vi.stubGlobal("document", { createElement: () => Object.assign(video, { removeAttribute: () => {} }) });
    return video;
  }

  it("reads the length the browser says", async () => {
    const element = browserWhose({ duration: 12.4 });
    const seconds = clipSeconds(video("v"));
    (element.onloadedmetadata as () => void)();
    expect(await seconds).toBe(12.4);
  });

  // A browser that never reads the video must not keep it from being added: the server reads it.
  it("gives up on a browser that never says, leaving the length to the server", async () => {
    vi.useFakeTimers();
    browserWhose({});
    const seconds = clipSeconds(video("v"), 3000);
    await vi.advanceTimersByTimeAsync(3000);
    expect(await seconds).toBeNull();
  });
});
