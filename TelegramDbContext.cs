using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Reflection.Emit;



public class Position
{
    [Key]
    public long GroupId { get; set; }
    public long LastProcessedMessageId { get; set; }
    public int ProcessedCount { get; set; }
}
public class Bio
{
    [Key]
    public long UserId { get; set; }
    public string Username { get; set; }
    public string FirstName { get; set; }
    public string LastName { get; set; }
}

public class Comment
{
    public int CommentId { get; set; }
    public long TelegramCommentId { get; set; }
    public string Text { get; set; }
    public DateTime Timestamp { get; set; }
    public long UserId { get; set; }
    public long PostId { get; set; }
}



public class Group
{
    public long GroupId { get; set; }
    public string GroupName { get; set; }
}

public class TelegramMessage
{
    public int MessageId { get; set; }
    public long TelegramMessageId { get; set; }
    public string Text { get; set; }
    public DateTime Timestamp { get; set; }
    public long UserId { get; set; }
    public long GroupId { get; set; }
}

public class TelegramDbContext : DbContext
{
    public DbSet<Bio> Bios { get; set; }
    public DbSet<Group> Groups { get; set; }
    public DbSet<TelegramMessage> Messages { get; set; }
    public DbSet<Comment> Comments { get; set; }
    public DbSet<Position> Positions { get; set; } 

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseNpgsql("Host=localhost;Port=5432;Database=TelegramDB;Username=postgres;Password=postgres");
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Bio>().HasKey(b => b.UserId);
        modelBuilder.Entity<Group>().HasKey(g => g.GroupId);
        modelBuilder.Entity<TelegramMessage>().HasKey(m => m.MessageId);
        modelBuilder.Entity<Comment>().HasKey(c => c.CommentId);
        modelBuilder.Entity<Position>().HasKey(p => p.GroupId); 

        modelBuilder.Entity<TelegramMessage>()
            .Property(m => m.MessageId)
            .ValueGeneratedOnAdd();

        modelBuilder.Entity<Comment>()
            .Property(c => c.CommentId)
            .ValueGeneratedOnAdd();
    }
}