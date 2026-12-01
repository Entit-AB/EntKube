using EntKube.Web.Components.Pages.Tenants;
using EntKube.Web.Services;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// The bucket browser asks for more when an upload would replace an object that is already in the
/// bucket: the old content is gone for good, so that takes Storage: Manage, while an upload under
/// new names only adds and takes Storage: Edit. The first answer comes from the listing on screen.
/// These tests pin what that listing may and may not be trusted to say.
/// </summary>
public class StorageBrowserOverwriteTests
{
    // A folder listing as the browser shows it: the files in "photos/", nothing more to fetch.
    private static StorageBrowseResult PhotosListing(bool isTruncated = false)
    {
        StorageBrowseResult listing = new()
        {
            IsTruncated = isTruncated
        };

        listing.Folders.Add("photos/2025/");
        listing.Objects.Add(new StorageObject { Key = "photos/beach.jpg", Prefix = "photos/" });
        listing.Objects.Add(new StorageObject { Key = "photos/forest.jpg", Prefix = "photos/" });

        return listing;
    }

    [Fact]
    public void OverwritesAnExistingObject_NameAlreadyInTheListing_Overwrites()
    {
        // Arrange — one of the chosen files has the name of a file the folder already holds.
        StorageBrowseResult listing = PhotosListing();

        // Act
        StorageBrowser.OverwriteAnswer answer = StorageBrowser.OverwritesAnExistingObject(
            listing, "photos/", "photos/", ["photos/new.jpg", "photos/beach.jpg"]);

        // Assert
        answer.Should().Be(StorageBrowser.OverwriteAnswer.Yes);
    }

    [Fact]
    public void OverwritesAnExistingObject_OnlyNewNamesInACompleteListing_DoesNotOverwrite()
    {
        // Arrange — every chosen name is free, and the listing holds the whole folder.
        StorageBrowseResult listing = PhotosListing();

        // Act
        StorageBrowser.OverwriteAnswer answer = StorageBrowser.OverwritesAnExistingObject(
            listing, "photos/", "photos/", ["photos/new.jpg", "photos/mountain.jpg"]);

        // Assert
        answer.Should().Be(StorageBrowser.OverwriteAnswer.No);
    }

    [Fact]
    public void OverwritesAnExistingObject_NoListing_CountsAsOverwrite()
    {
        // Arrange — the listing failed to load, so nothing on screen says which names are taken.

        // Act
        StorageBrowser.OverwriteAnswer answer = StorageBrowser.OverwritesAnExistingObject(
            null, null, "photos/", ["photos/new.jpg"]);

        // Assert
        answer.Should().Be(StorageBrowser.OverwriteAnswer.Yes);
    }

    [Fact]
    public void OverwritesAnExistingObject_ListingOfAnotherFolder_CountsAsOverwrite()
    {
        // Arrange — the person has just opened "documents/"; while it loads, the "photos/" listing is
        // still the one in memory. It says nothing about "documents/", even though the name is not in it.
        StorageBrowseResult listing = PhotosListing();

        // Act
        StorageBrowser.OverwriteAnswer answer = StorageBrowser.OverwritesAnExistingObject(
            listing, "photos/", "documents/", ["documents/report.pdf"]);

        // Assert
        answer.Should().Be(StorageBrowser.OverwriteAnswer.Yes);
    }

    [Fact]
    public void OverwritesAnExistingObject_ListingNotTiedToAFolder_CountsAsOverwrite()
    {
        // Arrange — a listing whose folder is not known cannot be trusted for any folder.
        StorageBrowseResult listing = PhotosListing();

        // Act
        StorageBrowser.OverwriteAnswer answer = StorageBrowser.OverwritesAnExistingObject(
            listing, null, "photos/", ["photos/new.jpg"]);

        // Assert
        answer.Should().Be(StorageBrowser.OverwriteAnswer.Yes);
    }

    [Fact]
    public void OverwritesAnExistingObject_NewNamesInATruncatedListing_AsksTheBucket()
    {
        // Arrange — the folder holds more than one page of entries, so a name missing from the page
        // may still be in the bucket. The listing cannot say; the bucket has to be asked.
        StorageBrowseResult listing = PhotosListing(isTruncated: true);

        // Act
        StorageBrowser.OverwriteAnswer answer = StorageBrowser.OverwritesAnExistingObject(
            listing, "photos/", "photos/", ["photos/new.jpg"]);

        // Assert
        answer.Should().Be(StorageBrowser.OverwriteAnswer.AskTheBucket);
    }

    [Fact]
    public void OverwritesAnExistingObject_ListedNameInATruncatedListing_Overwrites()
    {
        // Arrange — the page is only part of the folder, but the name is on it: that much is certain.
        StorageBrowseResult listing = PhotosListing(isTruncated: true);

        // Act
        StorageBrowser.OverwriteAnswer answer = StorageBrowser.OverwritesAnExistingObject(
            listing, "photos/", "photos/", ["photos/forest.jpg"]);

        // Assert
        answer.Should().Be(StorageBrowser.OverwriteAnswer.Yes);
    }

    [Fact]
    public async Task AnyAlreadyInTheBucketAsync_BucketCannotAnswer_CountsAsTaken()
    {
        // Arrange — the bucket fails to answer (no access, the endpoint down). That is not a "no",
        // so nobody can say the name is free.
        Func<string, Task<bool>> exists = _ => Task.FromException<bool>(new HttpRequestException("endpoint down"));

        // Act
        bool taken = await StorageBrowser.AnyAlreadyInTheBucketAsync(exists, ["photos/new.jpg"]);

        // Assert
        taken.Should().BeTrue();
    }

    [Fact]
    public async Task AnyAlreadyInTheBucketAsync_NoNameInTheBucket_IsNotTaken()
    {
        // Arrange — the bucket says plainly that every chosen name is free.
        Func<string, Task<bool>> exists = _ => Task.FromResult(false);

        // Act
        bool taken = await StorageBrowser.AnyAlreadyInTheBucketAsync(
            exists, ["photos/new.jpg", "photos/mountain.jpg"]);

        // Assert
        taken.Should().BeFalse();
    }

    [Fact]
    public async Task AnyAlreadyInTheBucketAsync_OneNameInTheBucket_IsTakenAndStopsAsking()
    {
        // Arrange — the second of three names is already in the bucket. Once that is known the
        // answer cannot change, so the third name need not be asked about.
        List<string> asked = [];
        Func<string, Task<bool>> exists = key =>
        {
            asked.Add(key);
            return Task.FromResult(key == "photos/beach.jpg");
        };

        // Act
        bool taken = await StorageBrowser.AnyAlreadyInTheBucketAsync(
            exists, ["photos/new.jpg", "photos/beach.jpg", "photos/mountain.jpg"]);

        // Assert
        taken.Should().BeTrue();
        asked.Should().Equal("photos/new.jpg", "photos/beach.jpg");
    }
}
