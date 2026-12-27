using Domain.Agents;
using Shouldly;

namespace Tests.Unit.Domain.Agents;

// Each is a whole 310 by 2 picture an encoder wrote, the GIF of two frames.
public class PictureFileTests
{
    private const string Png =
        "iVBORw0KGgoAAAANSUhEUgAAATYAAAACCAIAAABdQmfxAAAACXBIWXMAAAABAAAAAQBPJcTWAAAAHElEQVR4nGP4y8AwikbRKBq0aOBd"
        + "MIpG0SjCgwBGb2Tb3ATzewAAAABJRU5ErkJggg==";
    private const string Gif =
        "R0lGODlhNgECAPcfMQAAACQAAEgAAGwAAJAAALQAANgAAPwAAAAkACQkAEgkAGwkAJAkALQkANgkAPwkAABIACRIAEhIAGxIAJBIALRI"
        + "ANhIAPxIAABsACRsAEhsAGxsAJBsALRsANhsAPxsAACQACSQAEiQAGyQAJCQALSQANiQAPyQAAC0ACS0AEi0AGy0AJC0ALS0ANi0APy0"
        + "AADYACTYAEjYAGzYAJDYALTYANjYAPzYAAD8ACT8AEj8AGz8AJD8ALT8ANj8APz8AAAAVSQAVUgAVWwAVZAAVbQAVdgAVfwAVQAkVSQk"
        + "VUgkVWwkVZAkVbQkVdgkVfwkVQBIVSRIVUhIVWxIVZBIVbRIVdhIVfxIVQBsVSRsVUhsVWxsVZBsVbRsVdhsVfxsVQCQVSSQVUiQVWyQ"
        + "VZCQVbSQVdiQVfyQVQC0VSS0VUi0VWy0VZC0VbS0Vdi0Vfy0VQDYVSTYVUjYVWzYVZDYVbTYVdjYVfzYVQD8VST8VUj8VWz8VZD8VbT8"
        + "Vdj8Vfz8VQAAqiQAqkgAqmwAqpAAqrQAqtgAqvwAqgAkqiQkqkgkqmwkqpAkqrQkqtgkqvwkqgBIqiRIqkhIqmxIqpBIqrRIqthIqvxI"
        + "qgBsqiRsqkhsqmxsqpBsqrRsqthsqvxsqgCQqiSQqkiQqmyQqpCQqrSQqtiQqvyQqgC0qiS0qki0qmy0qpC0qrS0qti0qvy0qgDYqiTY"
        + "qkjYqmzYqpDYqrTYqtjYqvzYqgD8qiT8qkj8qmz8qpD8qrT8qtj8qvz8qgAA/yQA/0gA/2wA/5AA/7QA/9gA//wA/wAk/yQk/0gk/2wk"
        + "/5Ak/7Qk/9gk//wk/wBI/yRI/0hI/2xI/5BI/7RI/9hI//xI/wBs/yRs/0hs/2xs/5Bs/7Rs/9hs//xs/wCQ/ySQ/0iQ/2yQ/5CQ/7SQ"
        + "/9iQ//yQ/wC0/yS0/0i0/2y0/5C0/7S0/9i0//y0/wDY/yTY/0jY/2zY/5DY/7TY/9jY//zY/wD8/yT8/0j8/2z8/5D8/7T8/9j8//z8"
        + "/yH/C05FVFNDQVBFMi4wAwEAAAAh+QQECgAfACwAAAAANgECAAAIKgAPCBxIsKDBgwgTKlzIsKHDhxAjSpxIsaLFixgzatzIsaPHjyBD"
        + "iswYEAAh+QQFCgAAACw1AQEAAQABAAAIBAABBAQAOw==";
    private const string LossyWebp =
        "UklGRlYAAABXRUJQVlA4IEoAAAAQBACdASo2AQIAPpFIoEylpCMiIagAsBIJaQB2AAAbbxivzp06dOmwAAD+7tPf//Abr4tpl//9zgf9"
        + "zgf9zgfxtaCYqt6HQIAAAA==";
    private const string LosslessWebp = "UklGRhwAAABXRUJQVlA4TA8AAAAvNUEAAAcQ9Y/+ByKi/wEA";
    private const string ExtendedWebp =
        "UklGRnoAAABXRUJQVlA4WAoAAAAQAAAANQEAAQAAQUxQSAoAAAABB9C/iAhERP8DVlA4IEoAAAAQBACdASo2AQIAPpFIoEylpCMiIagA"
        + "sBIJaQB2AAAbbxivzp06dOmwAAD+7tPf//Abr4tpl//9zgf9zgf9zgfxtaCYqt6HQIAAAA==";
    private const string Jpeg =
        "/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYwLjMxLjEwMgD/2wBDAAg+Pkk+SVVVVVVVVWRdZGhoaGRkZGRoaGhwcHCDg4NwcHBo"
        + "aHBwfHyDg4+Tj4eHg4eTk5ubm7q6srLZ2eD/////xABNAAEBAAAAAAAAAAAAAAAAAAAABgEBAQEAAAAAAAAAAAAAAAAAAAYHEAEAAAAA"
        + "AAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAAgE2AwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AiwEo38AAAAAAAAAAAAAA"
        + "AAAAAAAAAAAAAAAAAAAAAAAB/9k=";

    [Theory]
    [InlineData(Png, "image/png")]
    [InlineData(Gif, "image/gif")]
    [InlineData(LossyWebp, "image/webp")]
    [InlineData(LosslessWebp, "image/webp")]
    [InlineData(ExtendedWebp, "image/webp")]
    [InlineData(Jpeg, "image/jpeg")]
    public void AWholePicture_IsReadAsTheKindItIsAndItsLongerSide(string file, string mediaType) =>
        PictureFile.Of(Convert.FromBase64String(file)).ShouldBe(new PictureFile(mediaType, 310));

    [Theory]
    [InlineData(Png)]
    [InlineData(Gif)]
    [InlineData(LossyWebp)]
    [InlineData(LosslessWebp)]
    [InlineData(ExtendedWebp)]
    [InlineData(Jpeg)]
    public void APictureCutShortAnywhere_IsNone(string file)
    {
        var bytes = Convert.FromBase64String(file);

        Enumerable.Range(0, bytes.Length).Where(length => PictureFile.Of(bytes[..length]) is not null).ShouldBeEmpty();
    }

    // Some programs write past the end of a picture, and every reader stops at it.
    [Theory]
    [InlineData(Png)]
    [InlineData(Gif)]
    [InlineData(LossyWebp)]
    [InlineData(LosslessWebp)]
    [InlineData(ExtendedWebp)]
    [InlineData(Jpeg)]
    public void WhatFollowsAPicture_IsNoPartOfIt(string file) =>
        PictureFile.Of([.. Convert.FromBase64String(file), 0, 1, 2, 3]).ShouldNotBeNull().Edge.ShouldBe(310);

    [Fact]
    public void AnyOtherFile_IsNone() =>
        PictureFile.Of("not a picture at all, whatever its name says"u8).ShouldBeNull();
}